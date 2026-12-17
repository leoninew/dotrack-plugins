using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;

namespace DotRack.Plugin.Mirror.Agent;

/// <summary>
/// Configuration parameters for <see cref="RemoteProcessExecutor"/> on an active agent tunnel session.
/// </summary>
public sealed record AgentExecutionOptions
{
    /// <summary>Agent identifier owning this execution session.</summary>
    public required string AgentId { get; init; }

    /// <summary>Current tunnel generation assigned by the relay.</summary>
    public long Generation { get; init; }

    /// <summary>Default working directory when <c>EXEC_OPEN.cwd</c> is omitted.</summary>
    public string DefaultWorkDir { get; init; } = Environment.CurrentDirectory;

    /// <summary>Expected caller token verified locally via constant-time SHA-256 comparison.</summary>
    public string? ExpectedCallerToken { get; init; }

    /// <summary>When <see langword="true"/>, allows execution requests without caller token verification.</summary>
    public bool AllowNoCallerToken { get; init; }

    /// <summary>Maximum number of concurrently executing remote processes.</summary>
    public int MaxConcurrentStreams { get; init; } = 8;

    /// <summary>Maximum permitted timeout in seconds for any single command execution.</summary>
    public int MaxTimeoutSeconds { get; init; } = 3600;

    /// <summary>Per-stream sliding window size in bytes.</summary>
    public int StreamWindowBytes { get; init; } = MirrorProtocolConstants.StreamWindowBytes;

    /// <summary>Window replenishment threshold in bytes.</summary>
    public int WindowReplenishThresholdBytes { get; init; } = MirrorProtocolConstants.WindowReplenishThresholdBytes;

    /// <summary>Maximum raw data chunk size per frame in bytes.</summary>
    public int MaxChunkBytes { get; init; } = MirrorProtocolConstants.MaxChunkBytes;

    /// <summary>Grace period before escalating soft signals to <c>Process.Kill(entireProcessTree: true)</c>.</summary>
    public TimeSpan SignalGracePeriod { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Authentication mode (<c>auto</c>, <c>device</c>, or <c>token</c>).</summary>
    public MirrorAuthMode AuthMode { get; init; } = MirrorAuthMode.Auto;

    /// <summary>Optional Stage 2 device authentication service for verifying bound device tokens.</summary>
    public DeviceAuthService? DeviceAuthService { get; init; }

    /// <summary>Optional audit log writer receiving one record per execution attempt.</summary>
    public AuditLogWriter? AuditWriter { get; init; }
}

/// <summary>
/// Executes remote commands received over an agent tunnel session with local constant-time <c>callerToken</c> verification,
/// concurrency limiting, bidirectional sliding-window flow control, process-tree cleanup, and JSONL audit logging.
/// </summary>
public sealed class RemoteProcessExecutor : IAsyncDisposable
{
    private const int TimeoutExitCode = 124;

    private readonly AgentExecutionOptions _options;
    private readonly PrioritizedFrameSender _sender;
    private readonly TextWriter _diagnosticWriter;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<uint, ActiveStream> _streams = new();
    private readonly CancellationTokenSource _sessionCts = new();
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteProcessExecutor"/> class.
    /// </summary>
    public RemoteProcessExecutor(
        AgentExecutionOptions options,
        PrioritizedFrameSender sender,
        TextWriter diagnosticWriter)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(diagnosticWriter);

        _options = options;
        _sender = sender;
        _diagnosticWriter = diagnosticWriter;
        _concurrencyGate = new SemaphoreSlim(
            Math.Max(1, options.MaxConcurrentStreams),
            Math.Max(1, options.MaxConcurrentStreams));
    }

    /// <summary>Gets the number of currently active execution streams.</summary>
    public int ActiveStreamCount => _streams.Count;

    /// <summary>
    /// Dispatches an incoming <c>EXEC_OPEN</c> frame asynchronously without blocking the tunnel read loop.
    /// </summary>
    public void HandleExecOpen(uint streamId, ExecOpenPayload open)
    {
        ArgumentNullException.ThrowIfNull(open);

        if (streamId == 0 || Volatile.Read(ref _disposed) != 0 || _sessionCts.IsCancellationRequested)
        {
            return;
        }

        _ = Task.Run(() => ExecuteStreamAsync(streamId, open));
    }

    /// <summary>
    /// Delivers an incoming <c>STDIN_DATA</c> frame to the matching active execution stream.
    /// </summary>
    public void HandleStdinData(uint streamId, ReadOnlyMemory<byte> payload, bool fin)
    {
        if (!_streams.TryGetValue(streamId, out var stream))
        {
            return;
        }

        // Copy payload bytes because the caller's WebSocket buffer may be reused.
        var copy = payload.IsEmpty ? Array.Empty<byte>() : payload.ToArray();
        stream.EnqueueStdin(copy, fin);
    }

    /// <summary>
    /// Delivers an incoming <c>EXEC_SIGNAL</c> frame to the matching active execution stream.
    /// </summary>
    public void HandleExecSignal(uint streamId, ExecSignalPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (_streams.TryGetValue(streamId, out var stream))
        {
            stream.RequestSignal(payload.Signal);
        }
    }

    /// <summary>
    /// Adds outbound window credits received via <c>STREAM_WINDOW</c> to the matching active stream.
    /// </summary>
    public void HandleStreamWindow(uint streamId, int deltaBytes)
    {
        if (_streams.TryGetValue(streamId, out var stream))
        {
            stream.SendWindow.AddCredit(deltaBytes);
        }
    }

    /// <summary>
    /// Aborts the matching active stream when <c>STREAM_RESET</c> arrives from the relay/caller.
    /// </summary>
    public void HandleStreamReset(uint streamId, StreamResetPayload? payload)
    {
        if (_streams.TryGetValue(streamId, out var stream))
        {
            stream.AbortFromPeer(payload?.Code ?? MirrorErrorCodes.TunnelDisconnected, payload?.Reason ?? "Stream reset");
        }
    }

    /// <summary>
    /// Immediately aborts all active execution streams bound to <paramref name="grantId"/>,
    /// sending <c>STREAM_RESET</c> and killing their process trees.
    /// </summary>
    public int AbortStreamsByGrant(
        string grantId,
        string errorCode = MirrorErrorCodes.DeviceRevoked,
        string reason = "Device authorization has been revoked.")
    {
        if (string.IsNullOrWhiteSpace(grantId))
        {
            return 0;
        }

        var abortedCount = 0;
        foreach (var kvp in _streams)
        {
            if (string.Equals(kvp.Value.GrantId, grantId, StringComparison.Ordinal))
            {
                SendResetControl(kvp.Key, errorCode, reason);
                kvp.Value.AbortFromPeer(errorCode, reason);
                abortedCount++;
            }
        }

        return abortedCount;
    }

    /// <summary>
    /// Aborts all active streams and waits for their child process trees to terminate cleanly.
    /// </summary>
    public async Task AbortAllStreamsAsync()
    {
        try
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        var tasks = new List<Task>();
        foreach (var kvp in _streams)
        {
            kvp.Value.AbortFromDisconnect();
            if (kvp.Value.CompletionTask is { } task)
            {
                tasks.Add(task);
            }
        }

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort shutdown wait.
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await AbortAllStreamsAsync().ConfigureAwait(false);
        _sessionCts.Dispose();
        _concurrencyGate.Dispose();
    }

    private async Task ExecuteStreamAsync(uint streamId, ExecOpenPayload open)
    {
        var startedTimestamp = Stopwatch.GetTimestamp();
        var requestId = string.IsNullOrWhiteSpace(open.RequestId) ? $"req_{streamId}" : open.RequestId;
        var envKeys = open.Env is { Count: > 0 } ? open.Env.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray() : null;

        // 1. Authorize caller according to configured --auth-mode (auto | device | token)
        var auth = AuthorizeExecOpen(open);
        if (!auth.IsAuthorized)
        {
            var errCode = auth.ErrorCode ?? MirrorErrorCodes.CallerAuthFailed;
            SendResetControl(streamId, errCode, auth.ErrorMessage ?? "Authorization failed.");
            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = errCode,
                Argv = open.Argv ?? [],
                Shell = open.Shell,
                Cwd = open.Cwd,
                EnvKeys = envKeys,
                DurationMs = ElapsedMs(startedTimestamp),
                ErrorCode = errCode,
                ClientDeviceId = auth.ClientDeviceId ?? open.ClientDeviceId,
                GrantId = auth.GrantId,
                AuthMethod = auth.AuthMethod,
            }).ConfigureAwait(false);
            return;
        }

        // 2. Validate argv
        if (open.Argv is null || open.Argv.Count == 0 || string.IsNullOrWhiteSpace(open.Argv[0]))
        {
            SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, "EXEC_OPEN argv must be non-empty.");
            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = MirrorErrorCodes.InvalidRequest,
                Argv = open.Argv ?? [],
                Shell = open.Shell,
                Cwd = open.Cwd,
                EnvKeys = envKeys,
                DurationMs = ElapsedMs(startedTimestamp),
                ErrorCode = MirrorErrorCodes.InvalidRequest,
            }).ConfigureAwait(false);
            return;
        }

        // 3. Enforce concurrency limit
        if (!_concurrencyGate.Wait(0))
        {
            SendResetControl(
                streamId,
                MirrorErrorCodes.MaxStreamsReached,
                $"Agent reached maximum concurrent executions ({_options.MaxConcurrentStreams}).");

            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = MirrorErrorCodes.MaxStreamsReached,
                Argv = open.Argv,
                Shell = open.Shell,
                Cwd = open.Cwd,
                EnvKeys = envKeys,
                DurationMs = ElapsedMs(startedTimestamp),
                ErrorCode = MirrorErrorCodes.MaxStreamsReached,
            }).ConfigureAwait(false);
            return;
        }

        ActiveStream? active = null;
        try
        {
            // 4. Resolve and validate working directory before spawning process so missing CWD
            // is distinguished cleanly from missing executable (exitCode 127).
            var effectiveWorkDir = string.IsNullOrWhiteSpace(open.Cwd)
                ? _options.DefaultWorkDir
                : open.Cwd.Trim();

            if (!Directory.Exists(effectiveWorkDir))
            {
                SendResetControl(
                    streamId,
                    MirrorErrorCodes.ExecStartFailed,
                    $"Working directory does not exist: '{effectiveWorkDir}'.");

                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = MirrorErrorCodes.ExecStartFailed,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = MirrorErrorCodes.ExecStartFailed,
                }).ConfigureAwait(false);
                return;
            }

            // 5. Register active stream before starting process so signals/resets/stdin are never missed
            active = new ActiveStream(
                streamId,
                _options.StreamWindowBytes,
                _options.WindowReplenishThresholdBytes,
                _options.SignalGracePeriod,
                _sessionCts.Token,
                auth.GrantId,
                auth.ClientDeviceId,
                auth.AuthMethod);

            if (!_streams.TryAdd(streamId, active))
            {
                SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, $"Duplicate streamId {streamId}.");
                return;
            }

            var runTask = RunProcessForStreamAsync(active, open, requestId, effectiveWorkDir, envKeys, startedTimestamp);
            active.CompletionTask = runTask;
            await runTask.ConfigureAwait(false);
        }
        finally
        {
            if (active is not null)
            {
                _streams.TryRemove(streamId, out _);
                active.Dispose();
            }

            _concurrencyGate.Release();
        }
    }

    private async Task RunProcessForStreamAsync(
        ActiveStream active,
        ExecOpenPayload open,
        string requestId,
        string effectiveWorkDir,
        IReadOnlyList<string>? envKeys,
        long startedTimestamp)
    {
        var startInfo = BuildProcessStartInfo(open, effectiveWorkDir);
        Process process;

        try
        {
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                SendResetControl(active.StreamId, MirrorErrorCodes.ExecStartFailed, $"Failed to start executable '{open.Argv[0]}'.");
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = MirrorErrorCodes.ExecStartFailed,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = MirrorErrorCodes.ExecStartFailed,
                }).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex) when (IsExecutableNotFound(ex))
        {
            var errMsg = $"mirror-agent: command not found: {open.Argv[0]}\n";
            var errBytes = Encoding.UTF8.GetBytes(errMsg);

            await TrySendDataFrameAsync(
                MirrorFrame.CreateBinary(MirrorFrameType.StderrData, active.StreamId, errBytes, fin: true),
                active.AbortedToken).ConfigureAwait(false);
            await TrySendDataFrameAsync(
                MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, active.StreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                active.AbortedToken).ConfigureAwait(false);
            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.ExecExit,
                    active.StreamId,
                    MirrorFrameFlags.Fin,
                    new ExecExitPayload
                    {
                        RequestId = requestId,
                        ExitCode = MirrorProtocolConstants.ExitCodeCommandNotFound,
                        TimedOut = false,
                        Cancelled = false,
                        DurationMs = ElapsedMs(startedTimestamp),
                    }),
                active.AbortedToken).ConfigureAwait(false);

            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = "completed",
                Argv = open.Argv,
                Shell = open.Shell,
                Cwd = effectiveWorkDir,
                EnvKeys = envKeys,
                ExitCode = MirrorProtocolConstants.ExitCodeCommandNotFound,
                DurationMs = ElapsedMs(startedTimestamp),
            }).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            SendResetControl(active.StreamId, MirrorErrorCodes.ExecStartFailed, $"Failed to start '{open.Argv[0]}': {ex.Message}");
            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = MirrorErrorCodes.ExecStartFailed,
                Argv = open.Argv,
                Shell = open.Shell,
                Cwd = effectiveWorkDir,
                EnvKeys = envKeys,
                DurationMs = ElapsedMs(startedTimestamp),
                ErrorCode = MirrorErrorCodes.ExecStartFailed,
            }).ConfigureAwait(false);
            return;
        }

        using (process)
        {
            active.AttachProcess(process);
            try
            {
            var startedAt = DateTimeOffset.UtcNow.ToString("O");
            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.ExecStarted,
                    active.StreamId,
                    MirrorFrameFlags.None,
                    new ExecStartedPayload
                    {
                        RequestId = requestId,
                        Pid = process.Id,
                        StartedAt = startedAt,
                        GrantId = active.GrantId,
                    }),
                active.AbortedToken).ConfigureAwait(false);

            // Effective timeout: clamp client request against agent maximum
            var effectiveTimeoutSec = open.TimeoutSec > 0
                ? Math.Min(open.TimeoutSec, _options.MaxTimeoutSeconds)
                : _options.MaxTimeoutSeconds;

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeoutSec));
            using var timeoutRegistration = timeoutCts.Token.Register(() => active.TriggerTimeout());

            Task stdinPump;
            if (!open.HasStdin)
            {
                TryCloseStdin(process);
                stdinPump = Task.CompletedTask;
            }
            else
            {
                stdinPump = PumpStdinAsync(active, process);
            }

            var stdoutPump = PumpOutputAsync(active, process.StandardOutput.BaseStream, MirrorFrameType.StdoutData);
            var stderrPump = PumpOutputAsync(active, process.StandardError.BaseStream, MirrorFrameType.StderrData);

            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }

            // Close stdin pump once process has exited
            active.CompleteStdin();
            TryCloseStdin(process);

            // Drain all stdout and stderr frames strictly before sending EXEC_EXIT.
            // If the process was killed due to abort/disconnect, SendWindow is already aborted so pumps exit immediately.
            // If killed by timeout or signal, allow a bounded drain window in case a grandchild held pipe handles.
            var pumpsTask = Task.WhenAll(stdoutPump, stderrPump);
            if (active.WasAborted)
            {
                try
                {
                    await pumpsTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                    // Aborted stream: ignore partial drain failure.
                }
            }
            else if (active.TimedOut || active.Cancelled)
            {
                try
                {
                    await pumpsTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    active.SendWindow.Abort();
                }
                catch
                {
                    // Ignore pump cancellation.
                }
            }
            else
            {
                try
                {
                    await pumpsTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Aborted concurrently while draining.
                }
            }

            try
            {
                await stdinPump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Stdin pump ended or aborted.
            }

            var durationMs = ElapsedMs(startedTimestamp);

            if (active.WasAborted)
            {
                var outcome = active.AbortCode == MirrorErrorCodes.TunnelDisconnected
                    ? "tunnel_disconnected"
                    : "stream_reset";

                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = outcome,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = durationMs,
                    TimedOut = active.TimedOut,
                    Cancelled = true,
                    ErrorCode = active.AbortCode,
                    ClientDeviceId = active.ClientDeviceId,
                    GrantId = active.GrantId,
                    AuthMethod = active.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }

            var exitCode = active.TimedOut
                ? TimeoutExitCode
                : NormalizeExitCode(process.ExitCode);

            var exitPayload = new ExecExitPayload
            {
                RequestId = requestId,
                ExitCode = exitCode,
                TimedOut = active.TimedOut,
                Cancelled = active.Cancelled,
                DurationMs = durationMs,
            };

            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(MirrorFrameType.ExecExit, active.StreamId, MirrorFrameFlags.Fin, exitPayload),
                active.AbortedToken).ConfigureAwait(false);

            var auditOutcome = active.TimedOut
                ? "timed_out"
                : active.Cancelled
                    ? "cancelled"
                    : "completed";

            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = auditOutcome,
                Argv = open.Argv,
                Shell = open.Shell,
                Cwd = effectiveWorkDir,
                EnvKeys = envKeys,
                ExitCode = exitCode,
                DurationMs = durationMs,
                TimedOut = active.TimedOut,
                Cancelled = active.Cancelled,
                ClientDeviceId = active.ClientDeviceId,
                GrantId = active.GrantId,
                AuthMethod = active.AuthMethod,
            }).ConfigureAwait(false);
            }
            finally
            {
                // Detach under ActiveStream's gate before `using (process)` disposes the Win32/POSIX handle,
                // guaranteeing any in-flight Process.Kill(entireProcessTree: true) finishes killing descendants first.
                active.DetachProcess();
            }
        }
    }

    private async Task PumpStdinAsync(ActiveStream active, Process process)
    {
        try
        {
            var baseStream = process.StandardInput.BaseStream;
            await foreach (var chunk in active.StdinReader.ReadAllAsync(active.AbortedToken).ConfigureAwait(false))
            {
                if (chunk.Data.Length > 0)
                {
                    await baseStream.WriteAsync(chunk.Data, active.AbortedToken).ConfigureAwait(false);
                    await baseStream.FlushAsync(active.AbortedToken).ConfigureAwait(false);

                    var replenish = active.ReceiveWindow.RecordConsumed(chunk.Data.Length);
                    if (replenish > 0)
                    {
                        var windowFrame = MirrorFrame.CreateJson(
                            MirrorFrameType.StreamWindow,
                            active.StreamId,
                            MirrorFrameFlags.None,
                            new StreamWindowPayload { DeltaBytes = replenish });
                        _sender.TryEnqueueControl(windowFrame);
                    }
                }

                if (chunk.Fin)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            // Child closed stdin early (broken pipe).
        }
        catch (ObjectDisposedException)
        {
            // Child exited and disposed stdin.
        }
        catch (OperationCanceledException)
        {
            // Stream aborted or process exited.
        }
        finally
        {
            TryCloseStdin(process);
        }
    }

    private async Task PumpOutputAsync(ActiveStream active, Stream sourceStream, MirrorFrameType frameType)
    {
        var maxChunk = Math.Clamp(_options.MaxChunkBytes, 1024, MirrorProtocolConstants.MaxChunkBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(maxChunk);
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await sourceStream
                        .ReadAsync(buffer.AsMemory(0, maxChunk), active.AbortedToken)
                        .ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (bytesRead == 0)
                {
                    break;
                }

                var offset = 0;
                while (offset < bytesRead)
                {
                    var remaining = bytesRead - offset;
                    var granted = await active.SendWindow
                        .AcquireAsync(remaining, active.AbortedToken)
                        .ConfigureAwait(false);

                    var chunkCopy = new byte[granted];
                    Buffer.BlockCopy(buffer, offset, chunkCopy, 0, granted);
                    offset += granted;

                    await _sender
                        .EnqueueDataAsync(
                            MirrorFrame.CreateBinary(frameType, active.StreamId, chunkCopy, fin: false),
                            active.AbortedToken)
                        .ConfigureAwait(false);
                }
            }

            if (!active.WasAborted)
            {
                await _sender
                    .EnqueueDataAsync(
                        MirrorFrame.CreateBinary(frameType, active.StreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                        active.AbortedToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Aborted or tunnel disconnected.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task TrySendDataFrameAsync(MirrorFrame frame, CancellationToken token)
    {
        try
        {
            await _sender.EnqueueDataAsync(frame, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Session closed.
        }
    }

    private void SendResetControl(uint streamId, string code, string reason)
    {
        var resetFrame = MirrorFrame.CreateJson(
            MirrorFrameType.StreamReset,
            streamId,
            MirrorFrameFlags.Fin,
            new StreamResetPayload
            {
                Code = code,
                Reason = reason,
            });
        _sender.TryEnqueueControl(resetFrame);
    }

    private async Task WriteAuditSafeAsync(MirrorAuditEntry entry)
    {
        if (_options.AuditWriter is null)
        {
            return;
        }

        try
        {
            await _options.AuditWriter.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                _diagnosticWriter.WriteLine($"[mirror:audit_warning] Failed to write audit entry: {ex.Message}");
            }
            catch
            {
                // Best-effort diagnostic logging.
            }
        }
    }

    internal static ProcessStartInfo BuildProcessStartInfo(ExecOpenPayload open, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (!open.Shell)
        {
            startInfo.FileName = open.Argv[0];
            for (var i = 1; i < open.Argv.Count; i++)
            {
                startInfo.ArgumentList.Add(open.Argv[i]);
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            var commandLine = open.Argv.Count == 1
                ? open.Argv[0]
                : string.Join(' ', open.Argv.Select(QuoteWindowsCmdArgument));
            startInfo.Arguments = $"/d /s /c \"{commandLine}\"";
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            if (open.Argv.Count == 1)
            {
                startInfo.ArgumentList.Add(open.Argv[0]);
            }
            else
            {
                startInfo.ArgumentList.Add("exec \"$@\"");
                startInfo.ArgumentList.Add("_");
                foreach (var arg in open.Argv)
                {
                    startInfo.ArgumentList.Add(arg);
                }
            }
        }

        if (open.Env is not null)
        {
            foreach (var (key, value) in open.Env)
            {
                if (!string.IsNullOrEmpty(key))
                {
                    startInfo.Environment[key] = value;
                }
            }
        }

        return startInfo;
    }

    private static string QuoteWindowsCmdArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            return "\"\"";
        }

        if (arg.IndexOfAny([' ', '\t', '"']) < 0)
        {
            return arg;
        }

        return "\"" + arg.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static bool IsExecutableNotFound(Exception ex)
    {
        if (ex is FileNotFoundException)
        {
            return true;
        }

        if (ex is Win32Exception win32)
        {
            // ERROR_FILE_NOT_FOUND (2) / ENOENT (2) or ERROR_PATH_NOT_FOUND (3)
            return win32.NativeErrorCode is 2 or 3;
        }

        return false;
    }

    private static int NormalizeExitCode(int rawExitCode)
    {
        if (rawExitCode is >= 0 and <= 255)
        {
            return rawExitCode;
        }

        // Preserve non-zero semantics for Windows NTSTATUS / negative exit codes within 0..255.
        return rawExitCode == 0 ? 0 : 1;
    }

    private static long ElapsedMs(long startedTimestamp)
    {
        return Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds));
    }

    private static void TryCloseStdin(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Already closed.
        }
        catch (InvalidOperationException)
        {
            // Process exited or disposed.
        }
    }

    private static void TryKillProcessTree(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Win32Exception)
        {
            // Process terminating or inaccessible.
        }
    }

    private static void TrySendPosixSignal(int pid, string signal)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var flag = signal switch
        {
            MirrorProtocolConstants.SignalInt => "-INT",
            MirrorProtocolConstants.SignalTerm => "-TERM",
            _ => "-TERM",
        };

        try
        {
            using var killer = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/kill",
                ArgumentList = { flag, pid.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            killer?.WaitForExit(500);
        }
        catch
        {
            // Fallback to Process.Kill(entireProcessTree: true) after grace period.
        }
    }

    private ExecAuthOutcome AuthorizeExecOpen(ExecOpenPayload open)
    {
        var hasDeviceCreds = !string.IsNullOrWhiteSpace(open.DeviceAuthToken) ||
                             !string.IsNullOrWhiteSpace(open.ClientDeviceId);

        switch (_options.AuthMode)
        {
            case MirrorAuthMode.Device:
                if (_options.DeviceAuthService is null)
                {
                    return new ExecAuthOutcome(false, MirrorErrorCodes.DeviceNotTrusted, "Device authentication service is not configured.", null, open.ClientDeviceId, "device");
                }

                if (!hasDeviceCreds)
                {
                    return new ExecAuthOutcome(false, MirrorErrorCodes.DeviceNotTrusted, "Device authentication is required by this agent (--auth-mode device).", null, null, "device");
                }

                var devOnly = _options.DeviceAuthService.ValidateDeviceAuthToken(open.ClientDeviceId, open.DeviceAuthToken);
                return devOnly.IsValid
                    ? new ExecAuthOutcome(true, null, null, devOnly.GrantId, devOnly.ClientDeviceId, "device")
                    : new ExecAuthOutcome(false, devOnly.ErrorCode ?? MirrorErrorCodes.InvalidDeviceAuth, $"Device authorization rejected ({devOnly.ErrorCode}).", devOnly.GrantId, devOnly.ClientDeviceId, "device");

            case MirrorAuthMode.Token:
                if (_options.AllowNoCallerToken)
                {
                    return new ExecAuthOutcome(true, null, null, null, null, "none");
                }

                return MirrorSecretHasher.FixedTimeEqualsSecret(open.CallerToken, _options.ExpectedCallerToken)
                    ? new ExecAuthOutcome(true, null, null, null, null, "token")
                    : new ExecAuthOutcome(false, MirrorErrorCodes.CallerAuthFailed, "Invalid or missing caller token.", null, null, "token");

            case MirrorAuthMode.Auto:
            default:
                if (hasDeviceCreds && _options.DeviceAuthService is not null)
                {
                    var devAuto = _options.DeviceAuthService.ValidateDeviceAuthToken(open.ClientDeviceId, open.DeviceAuthToken);
                    if (devAuto.IsValid)
                    {
                        return new ExecAuthOutcome(true, null, null, devAuto.GrantId, devAuto.ClientDeviceId, "device");
                    }

                    return new ExecAuthOutcome(false, devAuto.ErrorCode ?? MirrorErrorCodes.InvalidDeviceAuth, $"Device authorization rejected ({devAuto.ErrorCode}).", devAuto.GrantId, devAuto.ClientDeviceId, "device");
                }

                if (!string.IsNullOrEmpty(_options.ExpectedCallerToken) &&
                    MirrorSecretHasher.FixedTimeEqualsSecret(open.CallerToken, _options.ExpectedCallerToken))
                {
                    return new ExecAuthOutcome(true, null, null, null, null, "token");
                }

                if (_options.AllowNoCallerToken)
                {
                    return new ExecAuthOutcome(true, null, null, null, null, "none");
                }

                if (!string.IsNullOrEmpty(open.CallerToken) || !string.IsNullOrEmpty(_options.ExpectedCallerToken))
                {
                    return new ExecAuthOutcome(false, MirrorErrorCodes.CallerAuthFailed, "Invalid or missing caller token.", null, null, "token");
                }

                return new ExecAuthOutcome(false, MirrorErrorCodes.DeviceNotTrusted, "Device authentication or valid caller token is required.", null, open.ClientDeviceId, "device");
        }
    }

    private readonly record struct ExecAuthOutcome(
        bool IsAuthorized,
        string? ErrorCode,
        string? ErrorMessage,
        string? GrantId,
        string? ClientDeviceId,
        string AuthMethod);

    private sealed class ActiveStream : IDisposable
    {
        private readonly TimeSpan _signalGracePeriod;
        private readonly CancellationTokenSource _abortCts;
        private readonly Channel<(byte[] Data, bool Fin)> _stdinChannel;
        private readonly object _gate = new();
        private Process? _process;
        private int _timedOut;
        private int _cancelled;
        private int _aborted;
        private string? _abortCode;
        private int _disposed;

        public ActiveStream(
            uint streamId,
            int initialWindowBytes,
            int replenishThresholdBytes,
            TimeSpan signalGracePeriod,
            CancellationToken sessionToken,
            string? grantId = null,
            string? clientDeviceId = null,
            string? authMethod = null)
        {
            StreamId = streamId;
            GrantId = grantId;
            ClientDeviceId = clientDeviceId;
            AuthMethod = authMethod;
            _signalGracePeriod = signalGracePeriod;
            SendWindow = new StreamSendWindow(initialWindowBytes);
            ReceiveWindow = new StreamReceiveWindow(replenishThresholdBytes);
            _abortCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            _stdinChannel = Channel.CreateUnbounded<(byte[] Data, bool Fin)>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        }

        public uint StreamId { get; }

        public string? GrantId { get; }

        public string? ClientDeviceId { get; }

        public string? AuthMethod { get; }

        public StreamSendWindow SendWindow { get; }

        public StreamReceiveWindow ReceiveWindow { get; }

        public ChannelReader<(byte[] Data, bool Fin)> StdinReader => _stdinChannel.Reader;

        public CancellationToken AbortedToken => _abortCts.Token;

        public bool TimedOut => Volatile.Read(ref _timedOut) != 0;

        public bool Cancelled => Volatile.Read(ref _cancelled) != 0;

        public bool WasAborted => Volatile.Read(ref _aborted) != 0;

        public string? AbortCode => Volatile.Read(ref _abortCode);

        public Task? CompletionTask { get; set; }

        public void AttachProcess(Process process)
        {
            lock (_gate)
            {
                _process = process;
                if (WasAborted || TimedOut || Cancelled)
                {
                    TryKillProcessTree(process);
                }
            }
        }

        public void DetachProcess()
        {
            lock (_gate)
            {
                _process = null;
            }
        }

        public void EnqueueStdin(byte[] data, bool fin)
        {
            _stdinChannel.Writer.TryWrite((data, fin));
            if (fin)
            {
                _stdinChannel.Writer.TryComplete();
            }
        }

        public void CompleteStdin()
        {
            _stdinChannel.Writer.TryComplete();
        }

        public void TriggerTimeout()
        {
            if (Interlocked.Exchange(ref _timedOut, 1) != 0)
            {
                return;
            }

            lock (_gate)
            {
                TryKillProcessTree(_process);
            }
        }

        public void RequestSignal(string signal)
        {
            Interlocked.Exchange(ref _cancelled, 1);

            var normalized = string.IsNullOrWhiteSpace(signal)
                ? MirrorProtocolConstants.SignalInt
                : signal.Trim().ToUpperInvariant();

            if (normalized == MirrorProtocolConstants.SignalKill || OperatingSystem.IsWindows())
            {
                lock (_gate)
                {
                    TryKillProcessTree(_process);
                }

                return;
            }

            int pid;
            lock (_gate)
            {
                if (_process is null)
                {
                    return;
                }

                try
                {
                    pid = _process.Id;
                }
                catch
                {
                    return;
                }
            }

            // On Unix, attempt graceful SIGINT/SIGTERM first, then escalate to Kill(entireProcessTree: true) after grace period.
            _ = Task.Run(async () =>
            {
                try
                {
                    TrySendPosixSignal(pid, normalized);
                }
                catch
                {
                    // Process may have exited.
                }

                try
                {
                    await Task.Delay(_signalGracePeriod, AbortedToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Aborted early.
                }

                lock (_gate)
                {
                    TryKillProcessTree(_process);
                }
            });
        }

        public void AbortFromPeer(string code, string _)
        {
            AbortInternal(code);
        }

        public void AbortFromDisconnect()
        {
            AbortInternal(MirrorErrorCodes.TunnelDisconnected);
        }

        private void AbortInternal(string code)
        {
            if (Interlocked.Exchange(ref _aborted, 1) == 0)
            {
                Volatile.Write(ref _abortCode, code);
            }

            Interlocked.Exchange(ref _cancelled, 1);

            // Kill the entire process tree while holding _gate BEFORE cancelling I/O pumps so
            // `using (process)` cannot dispose the process handle mid-tree-walk on Windows.
            lock (_gate)
            {
                TryKillProcessTree(_process);
            }

            SendWindow.Abort();
            _stdinChannel.Writer.TryComplete();

            try
            {
                _abortCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            SendWindow.Abort();
            _stdinChannel.Writer.TryComplete();
            _abortCts.Dispose();
        }
    }
}
