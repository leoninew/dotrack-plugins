using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Workspace;

namespace Dotrack.Plugin.Mirror.Agent;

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

    /// <summary>Ed25519 device authentication service for verifying bound device tokens.</summary>
    public DeviceAuthService? DeviceAuthService { get; init; }

    /// <summary>Optional Stage 3 policy evaluator controlling commands, cwds, env keys, shell, and E2EE.</summary>
    public AgentPolicyEvaluator? PolicyEvaluator { get; init; }

    /// <summary>Optional Stage 3 detached background job manager for <c>--detach</c> executions.</summary>
    public DetachedJobManager? JobManager { get; init; }

    /// <summary>Agent Ed25519 device identifier used to sign Stage 4 E2EE handshakes.</summary>
    public string? AgentDeviceId { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 public key (base64url) included in signed Stage 4 E2EE handshakes.</summary>
    public string? AgentPublicKey { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 private key seed (base64url) used to sign Stage 4 E2EE handshakes.</summary>
    public string? AgentPrivateKeySeed { get; init; }

    /// <summary>Optional audit log writer receiving one record per execution attempt.</summary>
    public AuditLogWriter? AuditWriter { get; init; }

    /// <summary>Idle timeout without data progress for Stage 5 file transfer streams (default: 60s).</summary>
    public TimeSpan FileIdleTimeout { get; init; } = TimeSpan.FromSeconds(MirrorProtocolConstants.DefaultFileIdleTimeoutSeconds);

    /// <summary>Optional test hook overriding available free disk space checks for file uploads.</summary>
    internal Func<string, long?>? FreeSpaceProvider { get; init; }

    /// <summary>Optional test hook overriding the user home directory used when expanding remote <c>~</c> paths.</summary>
    internal string? UserHomeDirectoryOverride { get; init; }

    /// <summary>Optional callback invoked when an authenticated stream enters active execution.</summary>
    internal Action<ActiveSessionSnapshot>? OnSessionStarted { get; init; }

    /// <summary>Optional callback invoked when an active stream completes or aborts.</summary>
    internal Action<ActiveSessionSnapshot>? OnSessionEnded { get; init; }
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

        // Pre-register the active stream synchronously on the tunnel read loop BEFORE dispatching
        // ExecuteStreamAsync so pipelined STDIN_DATA (including FlagFin), EXEC_SIGNAL, STREAM_WINDOW,
        // and STREAM_RESET frames arriving immediately after EXEC_OPEN are never dropped.
        ActiveStream active;
        try
        {
            active = new ActiveStream(
                streamId,
                _options.StreamWindowBytes,
                _options.WindowReplenishThresholdBytes,
                _options.SignalGracePeriod,
                _sessionCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!_streams.TryAdd(streamId, active))
        {
            active.Dispose();
            SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, $"Duplicate streamId {streamId}.");
            return;
        }

        active.CompletionTask = Task.Run(() => ExecuteStreamAsync(active, open));
    }

    /// <summary>
    /// Delivers an incoming <c>STDIN_DATA</c> frame (preserving flags/version for E2EE authentication)
    /// to the matching active execution stream.
    /// </summary>
    public void HandleStdinData(MirrorFrame frame)
    {
        if (!_streams.TryGetValue(frame.StreamId, out var stream))
        {
            return;
        }

        // Copy payload bytes because the caller's WebSocket buffer may be reused.
        var copy = frame.Payload.IsEmpty ? Array.Empty<byte>() : frame.Payload.ToArray();
        var frameCopy = new MirrorFrame(frame.Version, frame.Type, frame.StreamId, frame.Flags, copy);
        stream.EnqueueStdin(frameCopy);
    }

    /// <summary>
    /// Delivers an incoming plaintext <c>STDIN_DATA</c> chunk to the matching active execution stream.
    /// </summary>
    public void HandleStdinData(uint streamId, ReadOnlyMemory<byte> payload, bool fin)
    {
        var flags = MirrorFrameFlags.Binary | (fin ? MirrorFrameFlags.Fin : MirrorFrameFlags.None);
        HandleStdinData(new MirrorFrame(MirrorProtocolConstants.Version, MirrorFrameType.StdinData, streamId, flags, payload));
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
    /// Returns non-secret snapshots of all currently active execution streams.
    /// </summary>
    public IReadOnlyList<ActiveSessionSnapshot> GetActiveSessionSnapshots()
    {
        var list = new List<ActiveSessionSnapshot>();
        foreach (var kvp in _streams)
        {
            if (kvp.Value.IsSessionActive)
            {
                list.Add(kvp.Value.ToSnapshot());
            }
        }

        return list;
    }

    /// <summary>
    /// Attempts to immediately abort a single active execution stream by <paramref name="streamId"/>.
    /// </summary>
    public bool TryAbortStream(
        uint streamId,
        string errorCode = MirrorErrorCodes.TransferAborted,
        string reason = "Disconnected by operator.")
    {
        if (_streams.TryGetValue(streamId, out var stream))
        {
            SendResetControl(streamId, errorCode, reason);
            stream.AbortFromPeer(errorCode, reason);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Immediately aborts all active execution streams matching <paramref name="deviceOrGrantId"/>
    /// (by <c>ClientDeviceId</c> or <c>GrantId</c>), sending <c>STREAM_RESET</c> and killing their process trees.
    /// </summary>
    public int AbortStreamsByDeviceOrGrant(
        string deviceOrGrantId,
        string errorCode = MirrorErrorCodes.TransferAborted,
        string reason = "Disconnected by operator.")
    {
        if (string.IsNullOrWhiteSpace(deviceOrGrantId))
        {
            return 0;
        }

        var selector = deviceOrGrantId.Trim();
        var abortedCount = 0;
        foreach (var kvp in _streams)
        {
            if (string.Equals(kvp.Value.GrantId, selector, StringComparison.Ordinal) ||
                string.Equals(kvp.Value.ClientDeviceId, selector, StringComparison.Ordinal))
            {
                SendResetControl(kvp.Key, errorCode, reason);
                kvp.Value.AbortFromPeer(errorCode, reason);
                abortedCount++;
            }
        }

        return abortedCount;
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

    private async Task ExecuteStreamAsync(ActiveStream active, ExecOpenPayload open)
    {
        var streamId = active.StreamId;
        var startedTimestamp = Stopwatch.GetTimestamp();
        var requestId = string.IsNullOrWhiteSpace(open.RequestId) ? $"req_{streamId}" : open.RequestId;
        var envKeys = open.Env is { Count: > 0 } ? open.Env.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray() : null;
        var acquiredConcurrencyGate = false;

        try
        {
            if (active.WasAborted || _sessionCts.IsCancellationRequested)
            {
                return;
            }

            // 1. Authorize caller via Ed25519 device grant credentials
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
                ClientDeviceId = auth.ClientDeviceId,
                GrantId = auth.GrantId,
                AuthMethod = auth.AuthMethod,
            }).ConfigureAwait(false);
            return;
        }

        var userHomeDirectory = string.IsNullOrWhiteSpace(_options.UserHomeDirectoryOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : _options.UserHomeDirectoryOverride;
        var effectiveWorkDir = string.IsNullOrWhiteSpace(open.Cwd)
            ? _options.DefaultWorkDir
            : MirrorWorkspaceResolver.ExpandUserHome(open.Cwd.Trim(), userHomeDirectory);

        // 2.5. Stage 3 remote policy evaluation (commands, cwds, shell, dangerous env, E2EE requirement, per-device overrides)
        if (_options.PolicyEvaluator is not null)
        {
            var policyResult = _options.PolicyEvaluator.Evaluate(open, effectiveWorkDir, auth.ClientDeviceId);
            if (!policyResult.Allowed)
            {
                var errCode = policyResult.ErrorCode ?? MirrorErrorCodes.PolicyDenied;
                var reason = policyResult.Reason ?? "Execution denied by agent policy.";
                SendResetControl(streamId, errCode, reason);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = errCode,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = errCode,
                    PolicyReason = reason,
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }
        }

        // 2.6. Stage 3 detached background job path (--detach)
        if (open.Detach == true)
        {
            if (open.E2ee is not null)
            {
                const string reason = "Cannot combine --detach with --e2ee.";
                SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, reason);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = MirrorErrorCodes.InvalidRequest,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = MirrorErrorCodes.InvalidRequest,
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }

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
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }

            if (_options.JobManager is null)
            {
                SendResetControl(streamId, MirrorErrorCodes.ExecStartFailed, "Detached job manager is not enabled on this agent.");
                return;
            }

            var jobStart = await _options.JobManager
                .StartJobAsync(open, effectiveWorkDir, auth.ClientDeviceId, auth.GrantId, _options.MaxTimeoutSeconds)
                .ConfigureAwait(false);

            if (!jobStart.Started || jobStart.Job is null)
            {
                var errCode = jobStart.ErrorCode ?? MirrorErrorCodes.ExecStartFailed;
                var errMsg = jobStart.ErrorMessage ?? "Failed to start detached job.";
                SendResetControl(streamId, errCode, errMsg);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = errCode,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = errCode,
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }

            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.ExecStarted,
                    streamId,
                    MirrorFrameFlags.None,
                    new ExecStartedPayload
                    {
                        RequestId = requestId,
                        Pid = jobStart.Job.Pid,
                        StartedAt = jobStart.Job.StartedAt,
                        GrantId = auth.GrantId,
                        JobId = jobStart.Job.JobId,
                    }),
                _sessionCts.Token).ConfigureAwait(false);

            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.ExecExit,
                    streamId,
                    MirrorFrameFlags.Fin,
                    new ExecExitPayload
                    {
                        RequestId = requestId,
                        ExitCode = 0,
                        TimedOut = false,
                        Cancelled = false,
                        DurationMs = ElapsedMs(startedTimestamp),
                    }),
                _sessionCts.Token).ConfigureAwait(false);

            await WriteAuditSafeAsync(new MirrorAuditEntry
            {
                RequestId = requestId,
                AgentId = _options.AgentId,
                Generation = _options.Generation,
                Outcome = "detached",
                Argv = open.Argv,
                Shell = open.Shell,
                Cwd = effectiveWorkDir,
                EnvKeys = envKeys,
                ExitCode = 0,
                DurationMs = ElapsedMs(startedTimestamp),
                ClientDeviceId = auth.ClientDeviceId,
                GrantId = auth.GrantId,
                AuthMethod = auth.AuthMethod,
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
                Cwd = effectiveWorkDir,
                EnvKeys = envKeys,
                DurationMs = ElapsedMs(startedTimestamp),
                ErrorCode = MirrorErrorCodes.MaxStreamsReached,
                ClientDeviceId = auth.ClientDeviceId,
                GrantId = auth.GrantId,
                AuthMethod = auth.AuthMethod,
            }).ConfigureAwait(false);
            return;
        }

        acquiredConcurrencyGate = true;

        // 4. Resolve and validate working directory before spawning process so missing CWD
        // is distinguished cleanly from missing executable (exitCode 127).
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
                ClientDeviceId = auth.ClientDeviceId,
                GrantId = auth.GrantId,
                AuthMethod = auth.AuthMethod,
            }).ConfigureAwait(false);
            return;
        }

        // 4.5. Stage 3/4 E2EE handshake with mandatory Agent Ed25519 anti-MITM signature
        MirrorE2eeSession? e2eeSession = null;
        E2eeHandshakePayload? agentE2eeHandshake = null;
        if (open.E2ee is not null)
        {
            if (string.IsNullOrWhiteSpace(_options.AgentDeviceId) ||
                string.IsNullOrWhiteSpace(_options.AgentPublicKey) ||
                string.IsNullOrWhiteSpace(_options.AgentPrivateKeySeed))
            {
                const string reason = "Agent Ed25519 identity is not configured to sign E2EE handshakes.";
                SendResetControl(streamId, MirrorErrorCodes.E2eeHandshakeFailed, reason);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = MirrorErrorCodes.E2eeHandshakeFailed,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = MirrorErrorCodes.E2eeHandshakeFailed,
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }

            try
            {
                var agentEphemeral = MirrorE2eeSession.GenerateEphemeralKeyPair();
                e2eeSession = MirrorE2eeSession.CreateForAgent(requestId, agentEphemeral, open.E2ee);
                agentE2eeHandshake = MirrorE2eeSession.SignAgentHandshake(
                    requestId,
                    _options.AgentId,
                    _options.AgentDeviceId,
                    _options.AgentPublicKey,
                    _options.AgentPrivateKeySeed,
                    open.E2ee.EphemeralPublicKey,
                    agentEphemeral.PublicKeyBase64Url);
            }
            catch (MirrorProtocolException ex)
            {
                SendResetControl(streamId, ex.ErrorCode, ex.Message);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Outcome = ex.ErrorCode,
                    Argv = open.Argv,
                    Shell = open.Shell,
                    Cwd = effectiveWorkDir,
                    EnvKeys = envKeys,
                    DurationMs = ElapsedMs(startedTimestamp),
                    ErrorCode = ex.ErrorCode,
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                }).ConfigureAwait(false);
                return;
            }
        }

        // 5. Bind authorization & E2EE metadata to the already-registered active stream
        var summary = open.Argv is { Count: > 0 } && !string.IsNullOrWhiteSpace(open.Argv[0])
            ? Path.GetFileName(open.Argv[0].Trim())
            : "exec";
        active.ConfigureSession(
            auth.GrantId,
            auth.ClientDeviceId,
            auth.AuthMethod,
            e2eeSession,
            agentE2eeHandshake,
            summary);

        if (active.WasAborted || _sessionCts.IsCancellationRequested)
        {
            return;
        }

        var sessionSnapshot = active.ToSnapshot();
        var notifiedStart = true;
        try
        {
            _options.OnSessionStarted?.Invoke(sessionSnapshot);
        }
        catch
        {
            // Ignore observer failures.
        }

        try
        {
            await RunProcessForStreamAsync(active, open, requestId, effectiveWorkDir, envKeys, startedTimestamp)
                .ConfigureAwait(false);
        }
        finally
        {
            if (notifiedStart)
            {
                try
                {
                    _options.OnSessionEnded?.Invoke(sessionSnapshot);
                }
                catch
                {
                    // Ignore observer failures.
                }
            }
        }
        }
        finally
        {
            _streams.TryRemove(streamId, out _);
            active.Dispose();

            if (acquiredConcurrencyGate)
            {
                _concurrencyGate.Release();
            }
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

            if (active.E2eeSession is not null)
            {
                await TrySendDataFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.ExecStarted,
                        active.StreamId,
                        MirrorFrameFlags.None,
                        new ExecStartedPayload
                        {
                            RequestId = requestId,
                            Pid = 0,
                            StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                            GrantId = active.GrantId,
                            E2ee = active.AgentE2eeHandshake,
                        }),
                    active.AbortedToken).ConfigureAwait(false);
            }

            var stderrFrame = active.E2eeSession is not null
                ? active.E2eeSession.EncryptFrame(MirrorFrameType.StderrData, active.StreamId, errBytes, fin: true)
                : MirrorFrame.CreateBinary(MirrorFrameType.StderrData, active.StreamId, errBytes, fin: true);
            var stdoutFrame = active.E2eeSession is not null
                ? active.E2eeSession.EncryptFrame(MirrorFrameType.StdoutData, active.StreamId, ReadOnlySpan<byte>.Empty, fin: true)
                : MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, active.StreamId, ReadOnlyMemory<byte>.Empty, fin: true);

            await TrySendDataFrameAsync(stderrFrame, active.AbortedToken).ConfigureAwait(false);
            await TrySendDataFrameAsync(stdoutFrame, active.AbortedToken).ConfigureAwait(false);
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
                ClientDeviceId = active.ClientDeviceId,
                GrantId = active.GrantId,
                AuthMethod = active.AuthMethod,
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
                        E2ee = active.AgentE2eeHandshake,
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
            await foreach (var frame in active.StdinReader.ReadAllAsync(active.AbortedToken).ConfigureAwait(false))
            {
                var wireLength = frame.Payload.Length;
                ReadOnlyMemory<byte> plaintext;

                if (active.E2eeSession is not null)
                {
                    try
                    {
                        plaintext = active.E2eeSession.DecryptFrame(frame);
                    }
                    catch (MirrorProtocolException ex)
                    {
                        SendResetControl(active.StreamId, ex.ErrorCode, ex.Message);
                        active.AbortFromPeer(ex.ErrorCode, ex.Message);
                        return;
                    }
                }
                else
                {
                    plaintext = frame.Payload;
                }

                if (!plaintext.IsEmpty)
                {
                    await baseStream.WriteAsync(plaintext, active.AbortedToken).ConfigureAwait(false);
                    await baseStream.FlushAsync(active.AbortedToken).ConfigureAwait(false);
                }

                if (wireLength > 0)
                {
                    var replenish = active.ReceiveWindow.RecordConsumed(wireLength);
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

                if (frame.IsFin)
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
        var e2ee = active.E2eeSession;
        var maxPlaintextChunk = e2ee is not null
            ? Math.Clamp(_options.MaxChunkBytes, 1024, MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes)
            : Math.Clamp(_options.MaxChunkBytes, 1024, MirrorProtocolConstants.MaxChunkBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(maxPlaintextChunk);
        try
        {
            while (true)
            {
                int bytesRead;
                try
                {
                    bytesRead = await sourceStream
                        .ReadAsync(buffer.AsMemory(0, maxPlaintextChunk), active.AbortedToken)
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
                    if (e2ee is not null)
                    {
                        var desiredPlaintext = Math.Min(remaining, MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes);
                        var grantedWire = await active.SendWindow
                            .AcquireAtLeastAsync(
                                MirrorProtocolConstants.E2eeFrameOverheadBytes + 1,
                                desiredPlaintext + MirrorProtocolConstants.E2eeFrameOverheadBytes,
                                active.AbortedToken)
                            .ConfigureAwait(false);

                        var plainLen = grantedWire - MirrorProtocolConstants.E2eeFrameOverheadBytes;
                        var encryptedFrame = e2ee.EncryptFrame(
                            frameType,
                            active.StreamId,
                            buffer.AsSpan(offset, plainLen),
                            fin: false);
                        offset += plainLen;

                        await _sender
                            .EnqueueDataAsync(encryptedFrame, active.AbortedToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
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
            }

            if (!active.WasAborted)
            {
                if (e2ee is not null)
                {
                    await active.SendWindow
                        .AcquireAtLeastAsync(
                            MirrorProtocolConstants.E2eeFrameOverheadBytes,
                            MirrorProtocolConstants.E2eeFrameOverheadBytes,
                            active.AbortedToken)
                        .ConfigureAwait(false);

                    var finFrame = e2ee.EncryptFrame(frameType, active.StreamId, ReadOnlySpan<byte>.Empty, fin: true);
                    await _sender
                        .EnqueueDataAsync(finFrame, active.AbortedToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await _sender
                        .EnqueueDataAsync(
                            MirrorFrame.CreateBinary(frameType, active.StreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                            active.AbortedToken)
                        .ConfigureAwait(false);
                }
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

    private readonly record struct UnixProcessSnapshot(int Pid, long? StartTime);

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
            MirrorProtocolConstants.SignalKill => "-KILL",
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

    private static IReadOnlyList<UnixProcessSnapshot> SnapshotUnixDescendants(int rootPid)
    {
        if (OperatingSystem.IsWindows() || rootPid <= 0)
        {
            return [];
        }

        return OperatingSystem.IsLinux() && Directory.Exists("/proc")
            ? SnapshotLinuxDescendants(rootPid)
            : SnapshotUnixDescendantsViaPs(rootPid);
    }

    private static List<UnixProcessSnapshot> SnapshotLinuxDescendants(int rootPid)
    {
        var childrenByParent = new Dictionary<int, List<UnixProcessSnapshot>>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(dir);
                if (!int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid))
                {
                    continue;
                }

                if (!TryReadLinuxProcStat(pid, out var ppid, out var startTime, out var state) || state == 'Z')
                {
                    continue;
                }

                if (!childrenByParent.TryGetValue(ppid, out var list))
                {
                    list = [];
                    childrenByParent[ppid] = list;
                }

                list.Add(new UnixProcessSnapshot(pid, startTime));
            }
        }
        catch
        {
            return [];
        }

        return CollectDescendantsBfs(rootPid, childrenByParent);
    }

    private static bool TryReadLinuxProcStat(int pid, out int ppid, out long startTime, out char state)
    {
        ppid = 0;
        startTime = 0;
        state = '\0';

        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var closeParen = stat.LastIndexOf(')');
            if (closeParen < 0 || closeParen + 2 >= stat.Length)
            {
                return false;
            }

            var fields = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length <= 19 || fields[0].Length == 0)
            {
                return false;
            }

            state = fields[0][0];
            return int.TryParse(fields[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ppid)
                && long.TryParse(fields[19], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out startTime);
        }
        catch
        {
            return false;
        }
    }

    private static List<UnixProcessSnapshot> SnapshotUnixDescendantsViaPs(int rootPid)
    {
        var childrenByParent = new Dictionary<int, List<UnixProcessSnapshot>>();
        try
        {
            using var ps = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/ps",
                ArgumentList = { "-eo", "pid=,ppid=" },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (ps is null)
            {
                return [];
            }

            var output = ps.StandardOutput.ReadToEnd();
            ps.WaitForExit(1000);

            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2
                    || !int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pid)
                    || !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ppid))
                {
                    continue;
                }

                if (!childrenByParent.TryGetValue(ppid, out var list))
                {
                    list = [];
                    childrenByParent[ppid] = list;
                }

                list.Add(new UnixProcessSnapshot(pid, null));
            }
        }
        catch
        {
            return [];
        }

        return CollectDescendantsBfs(rootPid, childrenByParent);
    }

    private static List<UnixProcessSnapshot> CollectDescendantsBfs(
        int rootPid,
        Dictionary<int, List<UnixProcessSnapshot>> childrenByParent)
    {
        var result = new List<UnixProcessSnapshot>();
        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (visited.Add(child.Pid))
                {
                    result.Add(child);
                    queue.Enqueue(child.Pid);
                }
            }
        }

        return result;
    }

    private static void TryKillUnixDescendants(IReadOnlyList<UnixProcessSnapshot> descendants)
    {
        if (OperatingSystem.IsWindows() || descendants.Count == 0)
        {
            return;
        }

        for (var i = descendants.Count - 1; i >= 0; i--)
        {
            var desc = descendants[i];
            if (OperatingSystem.IsLinux() && desc.StartTime.HasValue)
            {
                if (!TryReadLinuxProcStat(desc.Pid, out _, out var currentStartTime, out var state)
                    || state == 'Z'
                    || currentStartTime != desc.StartTime.Value)
                {
                    continue;
                }
            }

            TrySendPosixSignal(desc.Pid, MirrorProtocolConstants.SignalKill);
        }
    }

    internal ExecAuthOutcome AuthorizeCredentials(string? clientDeviceId, string? deviceAuthToken)
    {
        if (_options.DeviceAuthService is null)
        {
            return new ExecAuthOutcome(
                false,
                MirrorErrorCodes.DeviceNotTrusted,
                "Device authentication service is not configured.",
                null,
                clientDeviceId,
                "device");
        }

        if (string.IsNullOrWhiteSpace(clientDeviceId) || string.IsNullOrWhiteSpace(deviceAuthToken))
        {
            return new ExecAuthOutcome(
                false,
                MirrorErrorCodes.DeviceNotTrusted,
                "Ed25519 device authentication is required. Pair this client with 'dotrack mirror join <dmj1_...>'.",
                null,
                clientDeviceId,
                "device");
        }

        var validated = _options.DeviceAuthService.ValidateDeviceAuthToken(clientDeviceId, deviceAuthToken);
        return validated.IsValid
            ? new ExecAuthOutcome(true, null, null, validated.GrantId, validated.ClientDeviceId, "device")
            : new ExecAuthOutcome(
                false,
                validated.ErrorCode ?? MirrorErrorCodes.InvalidDeviceAuth,
                $"Device authorization rejected ({validated.ErrorCode}).",
                validated.GrantId,
                validated.ClientDeviceId,
                "device");
    }

    private ExecAuthOutcome AuthorizeExecOpen(ExecOpenPayload open) =>
        AuthorizeCredentials(open.ClientDeviceId, open.DeviceAuthToken);

    internal readonly record struct ExecAuthOutcome(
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
        private readonly Channel<MirrorFrame> _stdinChannel;
        private readonly object _gate = new();
        private Process? _process;
        private string? _grantId;
        private string? _clientDeviceId;
        private string? _authMethod;
        private string? _summary;
        private int _sessionActive;
        private MirrorE2eeSession? _e2eeSession;
        private E2eeHandshakePayload? _agentE2eeHandshake;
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
            string? authMethod = null,
            MirrorE2eeSession? e2eeSession = null,
            E2eeHandshakePayload? agentE2eeHandshake = null)
        {
            StreamId = streamId;
            StartedAtIso = DateTimeOffset.UtcNow.ToString("O");
            _grantId = grantId;
            _clientDeviceId = clientDeviceId;
            _authMethod = authMethod;
            _e2eeSession = e2eeSession;
            _agentE2eeHandshake = agentE2eeHandshake;
            _signalGracePeriod = signalGracePeriod;
            SendWindow = new StreamSendWindow(initialWindowBytes);
            ReceiveWindow = new StreamReceiveWindow(replenishThresholdBytes);
            _abortCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            _stdinChannel = Channel.CreateUnbounded<MirrorFrame>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        }

        public uint StreamId { get; }

        public string StartedAtIso { get; }

        public bool IsSessionActive => Volatile.Read(ref _sessionActive) != 0;

        public string? GrantId => Volatile.Read(ref _grantId);

        public string? ClientDeviceId => Volatile.Read(ref _clientDeviceId);

        public string? AuthMethod => Volatile.Read(ref _authMethod);

        public MirrorE2eeSession? E2eeSession => Volatile.Read(ref _e2eeSession);

        public E2eeHandshakePayload? AgentE2eeHandshake => Volatile.Read(ref _agentE2eeHandshake);

        public ActiveSessionSnapshot ToSnapshot() => new()
        {
            StreamId = StreamId,
            Kind = "exec",
            ClientDeviceId = ClientDeviceId,
            GrantId = GrantId,
            E2ee = E2eeSession is not null,
            Summary = Volatile.Read(ref _summary),
            StartedAt = StartedAtIso,
        };

        public void ConfigureSession(
            string? grantId,
            string? clientDeviceId,
            string? authMethod,
            MirrorE2eeSession? e2eeSession,
            E2eeHandshakePayload? agentE2eeHandshake,
            string? summary = null)
        {
            Volatile.Write(ref _grantId, grantId);
            Volatile.Write(ref _clientDeviceId, clientDeviceId);
            Volatile.Write(ref _authMethod, authMethod);
            Volatile.Write(ref _agentE2eeHandshake, agentE2eeHandshake);
            Volatile.Write(ref _summary, summary);
            Volatile.Write(ref _sessionActive, 1);

            if (Volatile.Read(ref _disposed) != 0)
            {
                e2eeSession?.Dispose();
                return;
            }

            var previous = Interlocked.Exchange(ref _e2eeSession, e2eeSession);
            previous?.Dispose();

            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _e2eeSession, null)?.Dispose();
            }
        }

        public StreamSendWindow SendWindow { get; }

        public StreamReceiveWindow ReceiveWindow { get; }

        public ChannelReader<MirrorFrame> StdinReader => _stdinChannel.Reader;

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

        public void EnqueueStdin(MirrorFrame frame)
        {
            _stdinChannel.Writer.TryWrite(frame);
            if (frame.IsFin)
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

            // Snapshot Unix descendants BEFORE signalling pid so background grandchildren
            // reparented to PID 1 when a parent shell exits on SIGINT/SIGTERM are still cleaned up.
            var descendants = SnapshotUnixDescendants(pid);

            // On Unix, attempt graceful SIGINT/SIGTERM first, then escalate to Kill(entireProcessTree: true) after grace period.
            _ = Task.Run(async () =>
            {
                try
                {
                    TrySendPosixSignal(pid, normalized);
                    for (var i = descendants.Count - 1; i >= 0; i--)
                    {
                        TrySendPosixSignal(descendants[i].Pid, normalized);
                    }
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

                TryKillUnixDescendants(descendants);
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
            Interlocked.Exchange(ref _e2eeSession, null)?.Dispose();
            _abortCts.Dispose();
        }
    }
}
