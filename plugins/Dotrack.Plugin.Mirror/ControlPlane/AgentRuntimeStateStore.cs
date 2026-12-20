using System.Diagnostics;
using System.Globalization;
using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Multi-process-safe atomic storage for <c>&lt;DataDir&gt;/mirror/runtime-state.json</c>.
/// Stores strictly non-secret runtime metadata for <c>mirror up</c>, <c>mirror status</c>,
/// <c>mirror disconnect</c>, and future UI clients.
/// </summary>
public sealed class AgentRuntimeStateStore
{
    private readonly Func<int, bool> _isPidAlive;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentRuntimeStateStore"/> class.
    /// </summary>
    public AgentRuntimeStateStore(Func<int, bool>? isPidAlive = null)
    {
        _isPidAlive = isPidAlive ?? DefaultIsPidAlive;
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
    /// (<c>state</c> is <c>connected</c> or <c>connecting</c>, process PID is alive, and <c>updatedAt</c> is fresh within 60s).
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

        return _isPidAlive(state.Pid);
    }

    private static bool DefaultIsPidAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access denied implies the process still exists under another privilege level.
            return true;
        }
    }
}
