using System.Diagnostics;
using System.Globalization;
using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Observed operating system state for a candidate agent PID.
/// </summary>
public sealed record ProcessProbeResult(
    bool IsAlive,
    DateTimeOffset? StartTimeUtc = null);

/// <summary>
/// Multi-process-safe atomic storage for <c>&lt;DataDir&gt;/mirror/runtime-state.json</c>.
/// Stores strictly non-secret runtime metadata for <c>mirror up</c>, <c>mirror status</c>,
/// <c>mirror disconnect</c>, and future UI clients.
/// </summary>
public sealed class AgentRuntimeStateStore
{
    private readonly Func<int, ProcessProbeResult> _probeProcess;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentRuntimeStateStore"/> class.
    /// </summary>
    public AgentRuntimeStateStore(
        Func<int, bool>? isPidAlive = null,
        Func<int, ProcessProbeResult>? probeProcess = null)
    {
        if (probeProcess is not null)
        {
            _probeProcess = probeProcess;
        }
        else if (isPidAlive is not null)
        {
            _probeProcess = pid => new ProcessProbeResult(isPidAlive(pid), StartTimeUtc: null);
        }
        else
        {
            _probeProcess = DefaultProbeProcess;
        }
    }

    /// <summary>Returns the canonical path to <c>&lt;DataDir&gt;/mirror/runtime-state.json</c>.</summary>
    public static string GetRuntimeStatePath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "runtime-state.json");
    }

    /// <summary>
    /// Reads the current <see cref="AgentRuntimeState"/> snapshot, or returns <see langword="null"/> when absent.
    /// </summary>
    public AgentRuntimeState? Read(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        return AtomicJsonFileStore.ReadOrDefault<AgentRuntimeState>(GetRuntimeStatePath(dataDirectory));
    }

    /// <summary>
    /// Atomically persists <paramref name="state"/> to <c>runtime-state.json</c> with a refreshed <c>UpdatedAt</c> timestamp.
    /// </summary>
    public AgentRuntimeState Write(string dataDirectory, AgentRuntimeState state, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var path = GetRuntimeStatePath(dataDirectory);
        var stamped = state with
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            UpdatedAt = (now ?? DateTimeOffset.UtcNow).ToString("O"),
        };

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            AtomicJsonFileStore.WriteAtomic(path, stamped);
            return stamped;
        });
    }

    /// <summary>
    /// Determines whether <paramref name="state"/> represents an active, live local agent process
    /// (<c>state</c> is <c>connected</c> or <c>connecting</c>, process PID is alive, <c>updatedAt</c> is fresh within 60s,
    /// and process start time matches within ±2s when both recorded and live timestamps are available).
    /// </summary>
    public bool IsAgentAlive(
        AgentRuntimeState? state,
        string? expectedAgentId = null,
        DateTimeOffset? now = null)
    {
        if (state is null || state.Pid <= 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedAgentId) &&
            !string.Equals(state.AgentId, expectedAgentId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        var normalizedState = state.State?.Trim().ToLowerInvariant();
        if (normalizedState is not ("connected" or "connecting"))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                state.UpdatedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var updatedAt))
        {
            return false;
        }

        var current = now ?? DateTimeOffset.UtcNow;
        var age = current - updatedAt;
        if (age > TimeSpan.FromSeconds(ControlPlaneSchema.LiveHeartbeatMaxAgeSeconds) ||
            age < TimeSpan.FromSeconds(-ControlPlaneSchema.LiveHeartbeatMaxAgeSeconds))
        {
            return false;
        }

        var probe = _probeProcess(state.Pid);
        if (!probe.IsAlive)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(state.ProcessStartTimeUtc) &&
            probe.StartTimeUtc.HasValue &&
            DateTimeOffset.TryParse(
                state.ProcessStartTimeUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var recordedStartUtc))
        {
            var delta = (probe.StartTimeUtc.Value.ToUniversalTime() - recordedStartUtc.ToUniversalTime()).Duration();
            if (delta > TimeSpan.FromSeconds(ControlPlaneSchema.ProcessStartTimeToleranceSeconds))
            {
                return false;
            }
        }

        return true;
    }

    private static ProcessProbeResult DefaultProbeProcess(int pid)
    {
        if (pid <= 0)
        {
            return new ProcessProbeResult(IsAlive: false, StartTimeUtc: null);
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                return new ProcessProbeResult(IsAlive: false, StartTimeUtc: null);
            }

            DateTimeOffset? startTimeUtc = null;
            try
            {
                var utcStart = DateTime.SpecifyKind(proc.StartTime.ToUniversalTime(), DateTimeKind.Utc);
                startTimeUtc = new DateTimeOffset(utcStart, TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or PlatformNotSupportedException)
            {
                // Access denied or unsupported platform query: fall back to alive + UpdatedAt heartbeat window.
            }

            return new ProcessProbeResult(IsAlive: true, StartTimeUtc: startTimeUtc);
        }
        catch (ArgumentException)
        {
            return new ProcessProbeResult(IsAlive: false, StartTimeUtc: null);
        }
        catch (InvalidOperationException)
        {
            return new ProcessProbeResult(IsAlive: false, StartTimeUtc: null);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access denied implies the process still exists under another privilege level.
            return new ProcessProbeResult(IsAlive: true, StartTimeUtc: null);
        }
    }
}
