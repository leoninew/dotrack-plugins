using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Agent;

/// <summary>
/// Runtime configuration for <see cref="MirrorAgentRunner"/>.
/// </summary>
public sealed record AgentRunnerOptions
{
    /// <summary>Relay base URI (<c>http(s)://</c> or <c>ws(s)://</c>).</summary>
    public required Uri RelayBaseUri { get; init; }

    /// <summary>Validated <c>agentId</c> identifying this node.</summary>
    public required string AgentId { get; init; }

    /// <summary>Agent Ed25519 device identifier presented in <c>AUTH_HELLO</c>.</summary>
    public required string AgentDeviceId { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 public key (unpadded base64url) presented in <c>AUTH_HELLO</c>.</summary>
    public required string AgentPublicKey { get; init; }

    /// <summary>16-character lowercase hex SHA-256 fingerprint of <see cref="AgentPublicKey"/>.</summary>
    public required string AgentFingerprint { get; init; }

    /// <summary>Agent 32-byte raw Ed25519 private key seed (unpadded base64url) used to sign tunnel challenges and E2EE handshakes.</summary>
    public required string AgentPrivateKeySeed { get; init; }

    /// <summary>Default working directory reported to the relay and used for remote commands.</summary>
    public string WorkDir { get; init; } = Environment.CurrentDirectory;

    /// <summary>Maximum number of concurrent executions allowed on this agent.</summary>
    public int MaxConcurrent { get; init; } = 8;

    /// <summary>Maximum execution timeout in seconds permitted on this agent.</summary>
    public int MaxTimeoutSeconds { get; init; } = 3600;

    /// <summary>Initial reconnect backoff delay in milliseconds.</summary>
    public int ReconnectMinMs { get; init; } = 500;

    /// <summary>Maximum reconnect backoff delay in milliseconds.</summary>
    public int ReconnectMaxMs { get; init; } = 30000;

    /// <summary>Agent version string reported in <c>AUTH_HELLO</c>.</summary>
    public string AgentVersion { get; init; } = MirrorProtocolConstants.DefaultRelayVersion;

    /// <summary>Host data directory where <c>mirror/audit.jsonl</c> is written.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Grace period before force-killing process trees on soft signals.</summary>
    public TimeSpan SignalGracePeriod { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Interval for polling local trust decisions and revocations (default 150ms).</summary>
    public TimeSpan ControlPollInterval { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Optional Stage 3 capability/routing tags declared in <c>AUTH_HELLO</c>.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Optional Stage 3 execution policy controlling commands, cwds, env keys, shell, and E2EE.</summary>
    public AgentPolicyConfig? Policy { get; init; }

    /// <summary>Optional pre-computed Stage 3 capabilities advertised in <c>AUTH_HELLO</c>.</summary>
    public AgentCapabilitiesPayload? Capabilities { get; init; }

    /// <summary>Optional structured lifecycle event sink (for example, <see cref="NdjsonMirrorEventSink"/> for <c>--events-json</c>).</summary>
    public IMirrorEventSink? EventSink { get; init; }

    /// <summary>Optional runtime state store override for <c>runtime-state.json</c>.</summary>
    public AgentRuntimeStateStore? RuntimeStateStore { get; init; }

    /// <summary>Optional control command store override for <c>control-commands.json</c>.</summary>
    public AgentControlCommandStore? ControlCommandStore { get; init; }

    /// <summary>Optional process ID override recorded in <c>runtime-state.json</c> (defaults to <c>Environment.ProcessId</c>).</summary>
    public int? ProcessIdOverride { get; init; }

    /// <summary>Optional process start time UTC override (ISO-8601 UTC) recorded in <c>runtime-state.json</c>.</summary>
    public string? ProcessStartTimeUtcOverride { get; init; }

    /// <summary>Optional per-instance nonce override recorded in <c>runtime-state.json</c>.</summary>
    public string? InstanceNonceOverride { get; init; }

    /// <summary>Optional hosting mode override (<c>foreground</c>, <c>service</c>, or <c>detached</c>).</summary>
    public string? HostingModeOverride { get; init; }

    /// <summary>
    /// Optional silence threshold before the agent proactively sends a tunnel <c>PING</c> probe.
    /// Defaults to <c>HeartbeatIntervalSec + HeartbeatTimeoutSec</c> negotiated in <c>AUTH_OK</c>.
    /// </summary>
    public TimeSpan? TunnelIdlePingInterval { get; init; }

    /// <summary>
    /// Optional timeout waiting for any inbound frame after an active tunnel <c>PING</c> probe before
    /// treating the tunnel as half-open and reconnecting. Defaults to <c>HeartbeatTimeoutSec</c>.
    /// </summary>
    public TimeSpan? TunnelPingTimeout { get; init; }
}

/// <summary>
/// Maintains a persistent outbound WebSocket tunnel to <c>/tunnel/v1</c> with prioritized control-over-data framing,
/// <c>PING</c>-&gt;<c>PONG</c> echoing, fast-fail on <c>AUTH_ERROR</c>, and exponential backoff with jitter on disconnects.
/// </summary>
public sealed class MirrorAgentRunner
{
    private readonly IMirrorWebSocketConnector _connector;
    private readonly TrustedDeviceStore _trustStore;
    private readonly JoinCodeStore _joinCodeStore;
    private readonly ToolCapabilityProber _capabilityProber;
    private readonly AgentRuntimeStateStore _runtimeStateStore;
    private readonly AgentControlCommandStore _controlCommandStore;
    private readonly IEnvironmentVariableProvider _envProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<double> _nextJitterSample;
    private readonly Func<DateTimeOffset> _utcNow;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorAgentRunner"/> class.
    /// </summary>
    public MirrorAgentRunner(
        IMirrorWebSocketConnector connector,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<double>? nextJitterSample = null,
        TrustedDeviceStore? trustStore = null,
        ToolCapabilityProber? capabilityProber = null,
        JoinCodeStore? joinCodeStore = null,
        AgentRuntimeStateStore? runtimeStateStore = null,
        AgentControlCommandStore? controlCommandStore = null,
        IEnvironmentVariableProvider? envProvider = null,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
        _trustStore = trustStore ?? new TrustedDeviceStore();
        _joinCodeStore = joinCodeStore ?? new JoinCodeStore();
        _capabilityProber = capabilityProber ?? new ToolCapabilityProber();
        _runtimeStateStore = runtimeStateStore ?? new AgentRuntimeStateStore();
        _controlCommandStore = controlCommandStore ?? new AgentControlCommandStore();
        _envProvider = envProvider ?? new SystemEnvironmentVariableProvider();
        _delayAsync = delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct));
        _nextJitterSample = nextJitterSample ?? (static () => Random.Shared.NextDouble());
        _utcNow = utcNowProvider ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Computes exponential reconnect backoff with ±25% jitter clamped to <c>[minMs, maxMs]</c>.
    /// </summary>
    public static TimeSpan ComputeReconnectDelay(int attempt, int minMs, int maxMs, double jitterUnit0To1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minMs, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMs, minMs);

        var clampedAttempt = Math.Clamp(attempt, 0, 20);
        var baseMs = (double)minMs * Math.Pow(2.0, clampedAttempt);
        var cappedMs = Math.Min(baseMs, maxMs);

        // Apply symmetric ±25% jitter while staying within [minMs, maxMs].
        var jitterFactor = 0.75 + (Math.Clamp(jitterUnit0To1, 0.0, 1.0) * 0.50);
        var jitteredMs = Math.Clamp(cappedMs * jitterFactor, minMs, maxMs);
        return TimeSpan.FromMilliseconds(Math.Round(jitteredMs));
    }

    /// <summary>
    /// Runs the agent tunnel loop until <paramref name="cancellationToken"/> is cancelled or authentication is rejected.
    /// </summary>
    public async Task<int> RunAsync(
        AgentRunnerOptions options,
        TextWriter stderrWriter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stderrWriter);

        var tunnelUri = MirrorRelayEndpoint.BuildWebSocketUri(options.RelayBaseUri, "/tunnel/v1");
        var (os, arch) = DetectAgentPlatform();
        using var auditWriter = new AuditLogWriter(AuditLogWriter.GetDefaultPath(options.DataDirectory));
        var deviceAuthService = new DeviceAuthService(
            _trustStore,
            options.DataDirectory,
            options.AgentId,
            joinCodeStore: _joinCodeStore,
            agentDeviceId: options.AgentDeviceId,
            agentPublicKey: options.AgentPublicKey,
            agentFingerprint: options.AgentFingerprint);
        var effectivePolicy = options.Policy ?? AgentPolicyConfig.Unrestricted;
        var policyEvaluator = new AgentPolicyEvaluator(effectivePolicy);
        var capabilities = options.Capabilities ?? _capabilityProber.BuildCapabilities(effectivePolicy);
        var eventSink = options.EventSink ?? NullMirrorEventSink.Instance;
        var runtimeStateStore = options.RuntimeStateStore ?? _runtimeStateStore;
        var controlCommandStore = options.ControlCommandStore ?? _controlCommandStore;
        var pid = options.ProcessIdOverride ?? Environment.ProcessId;
        var processStartTimeUtc = NormalizeOptional(options.ProcessStartTimeUtcOverride) ?? TryGetCurrentProcessStartTimeUtc();
        var instanceNonce = NormalizeOptional(options.InstanceNonceOverride)
            ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var hostingMode = ResolveHostingMode(
            options.HostingModeOverride,
            _envProvider.GetEnvironmentVariable(ControlPlaneSchema.HostingModeEnvVar));
        var startedAtIso = DateTimeOffset.UtcNow.ToString("O");
        var normalizedRelayUrl = options.RelayBaseUri.ToString().TrimEnd('/');

        // Detached job manager lives outside the reconnect loop so detached jobs survive tunnel disconnects.
        await using var jobManager = new DetachedJobManager(options.DataDirectory, options.AgentId);

        using var operatorStopCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operatorStopCts.Token);
        var runToken = linkedCts.Token;

        void PersistRuntimeState(
            string state,
            long generation,
            string? connectedAt,
            IReadOnlyList<ActiveSessionSnapshot> sessions)
        {
            if (string.IsNullOrWhiteSpace(options.DataDirectory))
            {
                return;
            }

            try
            {
                runtimeStateStore.Write(options.DataDirectory, new AgentRuntimeState
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Pid = pid,
                    ProcessStartTimeUtc = processStartTimeUtc,
                    InstanceNonce = instanceNonce,
                    HostingMode = hostingMode,
                    AgentId = options.AgentId,
                    AgentDeviceId = options.AgentDeviceId,
                    AgentFingerprint = options.AgentFingerprint,
                    RelayUrl = normalizedRelayUrl,
                    WorkDir = options.WorkDir,
                    State = state,
                    Generation = generation,
                    StartedAt = startedAtIso,
                    ConnectedAt = connectedAt,
                    ActiveSessions = sessions,
                });
            }
            catch
            {
                // Best-effort runtime state snapshot; never crash tunnel loop on transient file contention.
            }
        }

        eventSink.Emit(new MirrorLifecycleEvent
        {
            Event = "agent_starting",
            AgentId = options.AgentId,
            RelayUrl = normalizedRelayUrl,
        });
        PersistRuntimeState("starting", generation: 0, connectedAt: null, []);

        var attempt = 0;
        long lastGeneration = 0;
        var stopReason = "stopped";

        try
        {
            while (!runToken.IsCancellationRequested)
            {
                PersistRuntimeState("connecting", lastGeneration, connectedAt: null, []);

                SessionOutcome outcome;
                try
                {
                    outcome = await RunSingleSessionAsync(
                        tunnelUri,
                        options,
                        os,
                        arch,
                        capabilities,
                        policyEvaluator,
                        jobManager,
                        auditWriter,
                        deviceAuthService,
                        eventSink,
                        controlCommandStore,
                        operatorStopCts,
                        (state, gen, connAt, sessions) =>
                        {
                            lastGeneration = gen;
                            PersistRuntimeState(state, gen, connAt, sessions);
                        },
                        stderrWriter,
                        runToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (operatorStopCts.IsCancellationRequested)
                {
                    stopReason = "operator_stop";
                    return ExitCodes.Success;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    stopReason = "cancelled";
                    return ExitCodes.Cancelled;
                }
                catch (Exception ex) when (ex is FileNotFoundException or FileLoadException)
                {
                    var detail = MirrorErrorCodes.FormatExceptionDetail(ex);
                    stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.InternalError}] Fatal runtime load error (will not reconnect): {detail}");
                    stderrWriter.Flush();
                    eventSink.Emit(new MirrorLifecycleEvent
                    {
                        Event = "tunnel_disconnected",
                        AgentId = options.AgentId,
                        Generation = lastGeneration,
                        RelayUrl = normalizedRelayUrl,
                        Reason = detail,
                    });
                    stopReason = "fatal_load_error";
                    return ExitCodes.RuntimeError;
                }
                catch (Exception ex) when (IsTransientTunnelException(ex))
                {
                    var detail = MirrorErrorCodes.FormatExceptionDetail(ex);
                    stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.TunnelDisconnected}] Tunnel connection error: {detail}");
                    stderrWriter.Flush();
                    eventSink.Emit(new MirrorLifecycleEvent
                    {
                        Event = "tunnel_disconnected",
                        AgentId = options.AgentId,
                        Generation = lastGeneration,
                        RelayUrl = normalizedRelayUrl,
                        Reason = detail,
                    });
                    outcome = SessionOutcome.Disconnected;
                }

                if (outcome == SessionOutcome.AuthRejected)
                {
                    stopReason = MirrorErrorCodes.AuthFailed;
                    return MirrorProtocolConstants.ExitCodeTransportError;
                }

                if (outcome == SessionOutcome.StoppedByOperator || operatorStopCts.IsCancellationRequested)
                {
                    stopReason = "operator_stop";
                    return ExitCodes.Success;
                }

                if (outcome == SessionOutcome.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    stopReason = "cancelled";
                    return ExitCodes.Cancelled;
                }

                if (outcome == SessionOutcome.ConnectedThenDisconnected)
                {
                    attempt = 0;
                }

                var delay = ComputeReconnectDelay(attempt, options.ReconnectMinMs, options.ReconnectMaxMs, _nextJitterSample());
                attempt++;

                PersistRuntimeState("reconnecting", lastGeneration, connectedAt: null, []);
                eventSink.Emit(new MirrorLifecycleEvent
                {
                    Event = "tunnel_reconnecting",
                    AgentId = options.AgentId,
                    Generation = lastGeneration,
                    RelayUrl = normalizedRelayUrl,
                    Reason = $"attempt={attempt},delayMs={(int)delay.TotalMilliseconds}",
                });

                stderrWriter.WriteLine($"[mirror:reconnect] Reconnecting to {tunnelUri} in {(int)delay.TotalMilliseconds}ms (attempt {attempt})...");
                stderrWriter.Flush();

                try
                {
                    await _delayAsync(delay, runToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (operatorStopCts.IsCancellationRequested)
                {
                    stopReason = "operator_stop";
                    return ExitCodes.Success;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    stopReason = "cancelled";
                    return ExitCodes.Cancelled;
                }
            }

            if (operatorStopCts.IsCancellationRequested)
            {
                stopReason = "operator_stop";
                return ExitCodes.Success;
            }

            stopReason = "cancelled";
            return ExitCodes.Cancelled;
        }
        finally
        {
            PersistRuntimeState("stopped", lastGeneration, connectedAt: null, []);
            eventSink.Emit(new MirrorLifecycleEvent
            {
                Event = "agent_stopped",
                AgentId = options.AgentId,
                Generation = lastGeneration,
                RelayUrl = normalizedRelayUrl,
                Reason = stopReason,
            });
        }
    }

    private async Task<SessionOutcome> RunSingleSessionAsync(
        Uri tunnelUri,
        AgentRunnerOptions options,
        string os,
        string arch,
        AgentCapabilitiesPayload capabilities,
        AgentPolicyEvaluator policyEvaluator,
        DetachedJobManager jobManager,
        AuditLogWriter auditWriter,
        DeviceAuthService deviceAuthService,
        IMirrorEventSink eventSink,
        AgentControlCommandStore controlCommandStore,
        CancellationTokenSource operatorStopCts,
        Action<string, long, string?, IReadOnlyList<ActiveSessionSnapshot>> persistRuntimeState,
        TextWriter stderrWriter,
        CancellationToken cancellationToken)
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectCts.CancelAfter(TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds));

        await using var channel = await _connector
            .ConnectAsync(tunnelUri, connectCts.Token)
            .ConfigureAwait(false);

        var authHello = MirrorFrame.CreateJson(
            MirrorFrameType.AuthHello,
            streamId: 0,
            MirrorFrameFlags.Fin,
            new AuthHelloPayload
            {
                AgentId = options.AgentId,
                DeviceId = options.AgentDeviceId,
                KeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
                PublicKey = options.AgentPublicKey,
                Os = os,
                Arch = arch,
                Hostname = Environment.MachineName,
                WorkDir = options.WorkDir,
                AgentVersion = options.AgentVersion,
                ProtocolVersion = MirrorProtocolConstants.Version,
                Tags = options.Tags is { Count: > 0 } ? options.Tags : null,
                Capabilities = capabilities,
            });

        await channel.SendFrameAsync(authHello, connectCts.Token).ConfigureAwait(false);

        // Step 2: Receive AUTH_CHALLENGE (6) or fast-fail AUTH_ERROR (3)
        var challengeFrame = await channel.ReceiveFrameAsync(connectCts.Token).ConfigureAwait(false);
        if (challengeFrame is null)
        {
            stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.TunnelDisconnected}] Relay closed connection during handshake.");
            stderrWriter.Flush();
            return SessionOutcome.Disconnected;
        }

        if (challengeFrame.Value.Type == MirrorFrameType.AuthError)
        {
            var err = challengeFrame.Value.DecodeJsonPayload<AuthErrorPayload>();
            var code = string.IsNullOrWhiteSpace(err.Code) ? MirrorErrorCodes.AuthFailed : err.Code;
            var message = string.IsNullOrWhiteSpace(err.Message) ? "Agent authentication rejected by relay." : err.Message;
            stderrWriter.WriteLine($"[mirror:{code}] {message}");
            stderrWriter.Flush();
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, code, CancellationToken.None).ConfigureAwait(false);
            return SessionOutcome.AuthRejected;
        }

        if (challengeFrame.Value.Type != MirrorFrameType.AuthChallenge)
        {
            stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.InvalidRequest}] Expected AUTH_CHALLENGE after AUTH_HELLO, got {challengeFrame.Value.Type}.");
            stderrWriter.Flush();
            return SessionOutcome.Disconnected;
        }

        var challenge = challengeFrame.Value.DecodeJsonPayload<AuthChallengePayload>();
        if (string.IsNullOrWhiteSpace(challenge.ChallengeId) || string.IsNullOrWhiteSpace(challenge.Nonce))
        {
            stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.InvalidRequest}] Relay sent malformed AUTH_CHALLENGE without challengeId or nonce.");
            stderrWriter.Flush();
            return SessionOutcome.Disconnected;
        }

        var canonicalTunnelAuth = Ed25519DeviceCrypto.BuildTunnelAuthMessage(
            options.AgentId,
            options.AgentDeviceId,
            options.AgentPublicKey,
            challenge.ChallengeId,
            challenge.Nonce);
        var tunnelSignature = Ed25519DeviceCrypto.SignBase64Url(options.AgentPrivateKeySeed, canonicalTunnelAuth);

        var authResponseFrame = MirrorFrame.CreateJson(
            MirrorFrameType.AuthResponse,
            streamId: 0,
            MirrorFrameFlags.Fin,
            new AuthResponsePayload
            {
                ChallengeId = challenge.ChallengeId,
                Signature = tunnelSignature,
            });
        await channel.SendFrameAsync(authResponseFrame, connectCts.Token).ConfigureAwait(false);

        // Step 3: Receive AUTH_OK (2) or fast-fail AUTH_ERROR (3)
        var authResponse = await channel.ReceiveFrameAsync(connectCts.Token).ConfigureAwait(false);
        if (authResponse is null)
        {
            stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.TunnelDisconnected}] Relay closed connection while awaiting AUTH_OK.");
            stderrWriter.Flush();
            return SessionOutcome.Disconnected;
        }

        if (authResponse.Value.Type == MirrorFrameType.AuthError)
        {
            var err = authResponse.Value.DecodeJsonPayload<AuthErrorPayload>();
            var code = string.IsNullOrWhiteSpace(err.Code) ? MirrorErrorCodes.AuthFailed : err.Code;
            var message = string.IsNullOrWhiteSpace(err.Message) ? "Agent authentication rejected by relay." : err.Message;
            stderrWriter.WriteLine($"[mirror:{code}] {message}");
            stderrWriter.Flush();
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, code, CancellationToken.None).ConfigureAwait(false);
            return SessionOutcome.AuthRejected;
        }

        if (authResponse.Value.Type != MirrorFrameType.AuthOk)
        {
            stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.InvalidRequest}] Expected AUTH_OK after AUTH_RESPONSE, got {authResponse.Value.Type}.");
            stderrWriter.Flush();
            return SessionOutcome.Disconnected;
        }

        var authOk = authResponse.Value.DecodeJsonPayload<AuthOkPayload>();
        var windowBytes = authOk.StreamWindowBytes > 0 ? authOk.StreamWindowBytes : MirrorProtocolConstants.StreamWindowBytes;
        var maxChunkBytes = authOk.MaxChunkBytes > 0 ? authOk.MaxChunkBytes : MirrorProtocolConstants.MaxChunkBytes;
        var heartbeatIntervalSec = authOk.HeartbeatIntervalSec > 0
            ? authOk.HeartbeatIntervalSec
            : MirrorProtocolConstants.HeartbeatIntervalSeconds;
        var heartbeatTimeoutSec = authOk.HeartbeatTimeoutSec > 0
            ? authOk.HeartbeatTimeoutSec
            : MirrorProtocolConstants.HeartbeatTimeoutSeconds;
        var writeTimeout = TimeSpan.FromSeconds(heartbeatTimeoutSec);
        var idlePingInterval = options.TunnelIdlePingInterval
            ?? TimeSpan.FromSeconds(heartbeatIntervalSec + heartbeatTimeoutSec);
        var pingTimeout = options.TunnelPingTimeout
            ?? TimeSpan.FromSeconds(heartbeatTimeoutSec);
        var liveness = new TunnelLivenessState(_utcNow, idlePingInterval, pingTimeout);

        var connectedAtIso = DateTimeOffset.UtcNow.ToString("O");
        var normalizedRelayUrl = options.RelayBaseUri.ToString().TrimEnd('/');

        stderrWriter.WriteLine(
            $"[mirror:connected] agentId={options.AgentId} deviceId={options.AgentDeviceId} fingerprint={options.AgentFingerprint} generation={authOk.Generation} relay={normalizedRelayUrl} workdir={options.WorkDir}");
        stderrWriter.Flush();

        eventSink.Emit(new MirrorLifecycleEvent
        {
            Event = "tunnel_connected",
            AgentId = options.AgentId,
            Generation = authOk.Generation,
            RelayUrl = normalizedRelayUrl,
        });

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var sender = new PrioritizedFrameSender(channel, writeTimeout, cancellationToken: sessionCts.Token);

        RemoteProcessExecutor? executorRef = null;
        AgentFileTransferHandler? fileTransferHandlerRef = null;

        IReadOnlyList<ActiveSessionSnapshot> CollectActiveSessions()
        {
            var combined = new List<ActiveSessionSnapshot>();
            if (executorRef is not null)
            {
                combined.AddRange(executorRef.GetActiveSessionSnapshots());
            }

            if (fileTransferHandlerRef is not null)
            {
                combined.AddRange(fileTransferHandlerRef.GetActiveSessionSnapshots());
            }

            combined.Sort(static (a, b) => a.StreamId.CompareTo(b.StreamId));
            return combined;
        }

        var executionOptions = new AgentExecutionOptions
        {
            AgentId = options.AgentId,
            Generation = authOk.Generation,
            DefaultWorkDir = options.WorkDir,
            DeviceAuthService = deviceAuthService,
            PolicyEvaluator = policyEvaluator,
            JobManager = jobManager,
            AgentDeviceId = options.AgentDeviceId,
            AgentPublicKey = options.AgentPublicKey,
            AgentPrivateKeySeed = options.AgentPrivateKeySeed,
            MaxConcurrentStreams = options.MaxConcurrent,
            MaxTimeoutSeconds = options.MaxTimeoutSeconds,
            StreamWindowBytes = windowBytes,
            WindowReplenishThresholdBytes = Math.Max(1, windowBytes / 2),
            MaxChunkBytes = maxChunkBytes,
            SignalGracePeriod = options.SignalGracePeriod,
            AuditWriter = auditWriter,
            OnSessionStarted = snapshot =>
            {
                eventSink.Emit(new MirrorLifecycleEvent
                {
                    Event = "session_started",
                    AgentId = options.AgentId,
                    Generation = authOk.Generation,
                    StreamId = snapshot.StreamId,
                    Kind = snapshot.Kind,
                    ClientDeviceId = snapshot.ClientDeviceId,
                    GrantId = snapshot.GrantId,
                    Summary = snapshot.Summary,
                });
                persistRuntimeState("connected", authOk.Generation, connectedAtIso, CollectActiveSessions());
            },
            OnSessionEnded = snapshot =>
            {
                eventSink.Emit(new MirrorLifecycleEvent
                {
                    Event = "session_ended",
                    AgentId = options.AgentId,
                    Generation = authOk.Generation,
                    StreamId = snapshot.StreamId,
                    Kind = snapshot.Kind,
                    ClientDeviceId = snapshot.ClientDeviceId,
                    GrantId = snapshot.GrantId,
                    Summary = snapshot.Summary,
                });
                persistRuntimeState("connected", authOk.Generation, connectedAtIso, CollectActiveSessions());
            },
        };

        await using var executor = new RemoteProcessExecutor(executionOptions, sender, stderrWriter);
        await using var fileTransferHandler = new AgentFileTransferHandler(
            executionOptions,
            sender,
            executor.AuthorizeCredentials,
            stderrWriter);
        executorRef = executor;
        fileTransferHandlerRef = fileTransferHandler;

        persistRuntimeState("connected", authOk.Generation, connectedAtIso, []);

        // Background control poll loop (~150ms) flushing operator pairing decisions, revocations,
        // local ControlPlane commands, active tunnel heartbeat watchdog, and periodic runtime-state heartbeats.
        var controlPollTask = Task.Run(() => RunControlPollLoopAsync(
            options,
            authOk.Generation,
            connectedAtIso,
            sender,
            executor,
            fileTransferHandler,
            deviceAuthService,
            controlCommandStore,
            eventSink,
            liveness,
            sessionCts,
            operatorStopCts,
            () => persistRuntimeState("connected", authOk.Generation, connectedAtIso, CollectActiveSessions()),
            stderrWriter,
            sessionCts.Token));

        // If the outbound writer faults, cancel the read loop immediately.
        var writerWatcher = sender.Completion.ContinueWith(
            _ =>
            {
                try
                {
                    sessionCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Session already ended.
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            while (!sessionCts.Token.IsCancellationRequested)
            {
                var incoming = await channel.ReceiveFrameAsync(sessionCts.Token).ConfigureAwait(false);
                if (incoming is null)
                {
                    break;
                }

                liveness.RecordInboundFrame();
                DispatchIncomingFrame(incoming.Value, sender, executor, fileTransferHandler, deviceAuthService, jobManager, eventSink, options.AgentId, authOk.Generation, stderrWriter, sessionCts.Token);
            }
        }
        catch (OperationCanceledException) when (operatorStopCts.IsCancellationRequested)
        {
            await executor.AbortAllStreamsAsync().ConfigureAwait(false);
            await fileTransferHandler.AbortAllAsync().ConfigureAwait(false);
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "agent stopping by operator", CancellationToken.None).ConfigureAwait(false);
            return SessionOutcome.StoppedByOperator;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await executor.AbortAllStreamsAsync().ConfigureAwait(false);
            await fileTransferHandler.AbortAllAsync().ConfigureAwait(false);
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "agent stopping", CancellationToken.None).ConfigureAwait(false);
            return SessionOutcome.Cancelled;
        }
        catch (Exception ex) when (IsTransientTunnelException(ex))
        {
            if (!liveness.TimedOut)
            {
                var detail = MirrorErrorCodes.FormatExceptionDetail(ex);
                stderrWriter.WriteLine($"[mirror:{MirrorErrorCodes.TunnelDisconnected}] Session interrupted: {detail}");
                stderrWriter.Flush();
            }
        }
        finally
        {
            await sessionCts.CancelAsync().ConfigureAwait(false);
            await executor.AbortAllStreamsAsync().ConfigureAwait(false);
            await fileTransferHandler.AbortAllAsync().ConfigureAwait(false);
            sender.Abort();
            try
            {
                await Task.WhenAll(writerWatcher, controlPollTask).ConfigureAwait(false);
            }
            catch
            {
                // Ignore watcher/poller shutdown errors.
            }
        }

        if (operatorStopCts.IsCancellationRequested)
        {
            return SessionOutcome.StoppedByOperator;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return SessionOutcome.Cancelled;
        }

        var closeInfo = channel.CloseStatus.HasValue
            ? $" (close={(int)channel.CloseStatus.Value} {channel.CloseStatusDescription})"
            : string.Empty;
        if (!liveness.TimedOut)
        {
            stderrWriter.WriteLine($"[mirror:disconnected] Tunnel closed{closeInfo}.");
            stderrWriter.Flush();
        }

        eventSink.Emit(new MirrorLifecycleEvent
        {
            Event = "tunnel_disconnected",
            AgentId = options.AgentId,
            Generation = authOk.Generation,
            RelayUrl = normalizedRelayUrl,
            Reason = liveness.TimedOut
                ? "heartbeat_timeout"
                : string.IsNullOrEmpty(closeInfo)
                    ? "tunnel_closed"
                    : closeInfo.Trim(),
        });
        return SessionOutcome.ConnectedThenDisconnected;
    }

    private async Task RunControlPollLoopAsync(
        AgentRunnerOptions options,
        long generation,
        string connectedAtIso,
        PrioritizedFrameSender sender,
        RemoteProcessExecutor executor,
        AgentFileTransferHandler fileTransferHandler,
        DeviceAuthService deviceAuthService,
        AgentControlCommandStore controlCommandStore,
        IMirrorEventSink eventSink,
        TunnelLivenessState liveness,
        CancellationTokenSource sessionCts,
        CancellationTokenSource operatorStopCts,
        Action refreshRuntimeState,
        TextWriter stderrWriter,
        CancellationToken cancellationToken)
    {
        _ = connectedAtIso;
        var dataDirectory = options.DataDirectory;
        var effectiveInterval = options.ControlPollInterval > TimeSpan.Zero ? options.ControlPollInterval : TimeSpan.FromMilliseconds(150);
        var lastHeartbeatTimestamp = Stopwatch.GetTimestamp();
        var heartbeatRefreshInterval = TimeSpan.FromSeconds(5);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var revocations = _trustStore.DrainPendingRevocations(dataDirectory);
                foreach (var revocation in revocations)
                {
                    deviceAuthService.InvalidateGrant(revocation.GrantId, revocation.ClientDeviceId);
                    var aborted = executor.AbortStreamsByGrant(
                        revocation.GrantId,
                        MirrorErrorCodes.DeviceRevoked,
                        "Device authorization has been revoked.") +
                        fileTransferHandler.AbortStreamsByGrant(
                            revocation.GrantId,
                            MirrorErrorCodes.DeviceRevoked,
                            "Device authorization has been revoked.");

                    var revokedFrame = MirrorFrame.CreateJson(
                        MirrorFrameType.GrantRevoked,
                        streamId: 0,
                        MirrorFrameFlags.Fin,
                        new GrantRevokedPayload
                        {
                            GrantId = revocation.GrantId,
                            ClientDeviceId = revocation.ClientDeviceId,
                        });
                    sender.TryEnqueueControl(revokedFrame);

                    eventSink.Emit(new MirrorLifecycleEvent
                    {
                        Event = "device_revoked",
                        AgentId = options.AgentId,
                        Generation = generation,
                        ClientDeviceId = revocation.ClientDeviceId,
                        GrantId = revocation.GrantId,
                        Summary = $"abortedStreams={aborted}",
                    });

                    stderrWriter.WriteLine(
                        $"[mirror:revoked] Revoked grant '{revocation.GrantId}' (device={revocation.ClientDeviceId ?? "unknown"}, localAbortedStreams={aborted}).");
                    stderrWriter.Flush();
                }

                var controlCommands = controlCommandStore.Drain(dataDirectory);
                foreach (var cmd in controlCommands)
                {
                    switch (cmd.Action?.Trim().ToLowerInvariant())
                    {
                        case ControlPlaneSchema.ActionDisconnectSession when cmd.StreamId is { } targetStreamId && targetStreamId > 0:
                            var abortedExec = executor.TryAbortStream(
                                targetStreamId,
                                MirrorErrorCodes.TransferAborted,
                                "Disconnected by operator.");
                            var abortedFile = !abortedExec && fileTransferHandler.TryAbortStream(
                                targetStreamId,
                                MirrorErrorCodes.TransferAborted,
                                "Disconnected by operator.");
                            eventSink.Emit(new MirrorLifecycleEvent
                            {
                                Event = "control_command_applied",
                                AgentId = options.AgentId,
                                Generation = generation,
                                StreamId = targetStreamId,
                                Reason = ControlPlaneSchema.ActionDisconnectSession,
                                Summary = (abortedExec || abortedFile) ? "aborted=1" : "aborted=0",
                            });
                            stderrWriter.WriteLine(
                                $"[mirror:control] Applied disconnect_session stream={targetStreamId} (matched={(abortedExec || abortedFile).ToString().ToLowerInvariant()}).");
                            stderrWriter.Flush();
                            refreshRuntimeState();
                            break;

                        case ControlPlaneSchema.ActionDisconnectDevice when !string.IsNullOrWhiteSpace(cmd.DeviceOrGrantId):
                            var selector = cmd.DeviceOrGrantId.Trim();
                            var disconnectCode = cmd.Revoke ? MirrorErrorCodes.DeviceRevoked : MirrorErrorCodes.TransferAborted;
                            var disconnectReason = cmd.Revoke
                                ? "Device authorization has been revoked."
                                : "Disconnected by operator.";
                            if (cmd.Revoke)
                            {
                                deviceAuthService.InvalidateGrant(selector, selector);
                            }

                            var totalAborted = executor.AbortStreamsByDeviceOrGrant(selector, disconnectCode, disconnectReason) +
                                fileTransferHandler.AbortStreamsByDeviceOrGrant(selector, disconnectCode, disconnectReason);
                            eventSink.Emit(new MirrorLifecycleEvent
                            {
                                Event = "control_command_applied",
                                AgentId = options.AgentId,
                                Generation = generation,
                                ClientDeviceId = selector,
                                Reason = ControlPlaneSchema.ActionDisconnectDevice,
                                Summary = $"revoke={cmd.Revoke.ToString().ToLowerInvariant()},aborted={totalAborted}",
                            });
                            stderrWriter.WriteLine(
                                $"[mirror:control] Applied disconnect_device selector={selector} revoke={cmd.Revoke.ToString().ToLowerInvariant()} abortedStreams={totalAborted}.");
                            stderrWriter.Flush();
                            refreshRuntimeState();
                            break;

                        case ControlPlaneSchema.ActionStopAgent:
                            eventSink.Emit(new MirrorLifecycleEvent
                            {
                                Event = "control_command_applied",
                                AgentId = options.AgentId,
                                Generation = generation,
                                Reason = ControlPlaneSchema.ActionStopAgent,
                            });
                            stderrWriter.WriteLine("[mirror:control] Received stop_agent command; stopping agent gracefully.");
                            stderrWriter.Flush();
                            try
                            {
                                await operatorStopCts.CancelAsync().ConfigureAwait(false);
                            }
                            catch (ObjectDisposedException)
                            {
                                // Already shutting down.
                            }

                            return;
                    }
                }

                if (liveness.IsProbeTimedOut(out var silentSeconds))
                {
                    if (liveness.TryMarkTimedOut())
                    {
                        stderrWriter.WriteLine(
                            $"[mirror:{MirrorErrorCodes.TunnelDisconnected}] Tunnel heartbeat timeout (no inbound frame for {silentSeconds:0.#}s; active ping unanswered after {liveness.PingTimeout.TotalSeconds:0.#}s).");
                        stderrWriter.Flush();
                        try
                        {
                            await sessionCts.CancelAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException)
                        {
                            // Session already ended.
                        }
                    }

                    return;
                }

                if (liveness.ShouldSendProbe())
                {
                    var probeSeq = liveness.BeginProbe();
                    var probePayload = Encoding.ASCII.GetBytes($"agent-hb:{probeSeq}");
                    if (!sender.TryEnqueueControl(MirrorFrame.Create(
                            MirrorFrameType.Ping,
                            streamId: 0,
                            MirrorFrameFlags.Fin,
                            probePayload)))
                    {
                        if (liveness.TryMarkTimedOut())
                        {
                            stderrWriter.WriteLine(
                                $"[mirror:{MirrorErrorCodes.TunnelDisconnected}] Tunnel heartbeat probe failed (outbound control queue closed).");
                            stderrWriter.Flush();
                            try
                            {
                                await sessionCts.CancelAsync().ConfigureAwait(false);
                            }
                            catch (ObjectDisposedException)
                            {
                                // Session already ended.
                            }
                        }

                        return;
                    }
                }

                if (!liveness.IsProbeInFlight &&
                    Stopwatch.GetElapsedTime(lastHeartbeatTimestamp) >= heartbeatRefreshInterval)
                {
                    lastHeartbeatTimestamp = Stopwatch.GetTimestamp();
                    refreshRuntimeState();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stderrWriter.WriteLine($"[mirror:control_poll_warning] {ex.Message}");
                stderrWriter.Flush();
            }

            try
            {
                await Task.Delay(effectiveInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static void DispatchIncomingFrame(
        MirrorFrame frame,
        PrioritizedFrameSender sender,
        RemoteProcessExecutor executor,
        AgentFileTransferHandler fileTransferHandler,
        DeviceAuthService deviceAuthService,
        DetachedJobManager jobManager,
        IMirrorEventSink eventSink,
        string agentId,
        long generation,
        TextWriter stderrWriter,
        CancellationToken sessionToken)
    {
        try
        {
            switch (frame.Type)
            {
                case MirrorFrameType.Ping:
                    // Echo exact payload (empty heartbeat or "probe:<n>") via high-priority control queue.
                    var payloadCopy = frame.Payload.IsEmpty ? ReadOnlyMemory<byte>.Empty : frame.Payload.ToArray();
                    sender.TryEnqueueControl(MirrorFrame.Create(
                        MirrorFrameType.Pong,
                        streamId: 0,
                        MirrorFrameFlags.Fin,
                        payloadCopy));
                    break;

                case MirrorFrameType.Pong:
                    break;

                case MirrorFrameType.PairRequest:
                    var pairReq = frame.DecodeJsonPayload<PairRequestPayload>();
                    eventSink.Emit(new MirrorLifecycleEvent
                    {
                        Event = "pair_request",
                        AgentId = agentId,
                        Generation = generation,
                        ClientDeviceId = pairReq.ClientDeviceId,
                        Summary = pairReq.DeviceLabel,
                    });
                    var immediateDecision = deviceAuthService.HandlePairRequest(pairReq, stderrWriter);
                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.PairDecision,
                        streamId: 0,
                        MirrorFrameFlags.Fin,
                        immediateDecision));
                    eventSink.Emit(new MirrorLifecycleEvent
                    {
                        Event = immediateDecision.Approved ? "device_approved" : "device_rejected",
                        AgentId = agentId,
                        Generation = generation,
                        ClientDeviceId = pairReq.ClientDeviceId,
                        GrantId = immediateDecision.GrantId,
                        Reason = immediateDecision.Reason,
                    });

                    break;

                case MirrorFrameType.GrantRevokedAck:
                    var ack = frame.DecodeJsonPayload<GrantRevokedAckPayload>();
                    stderrWriter.WriteLine(
                        $"[mirror:revoked-ack] Relay acknowledged revocation for grant '{ack.GrantId}' (relayClosedStreams={ack.ClosedStreams}).");
                    stderrWriter.Flush();
                    break;

                case MirrorFrameType.DeviceAuthChallenge:
                    var challengeReq = frame.DecodeJsonPayload<DeviceAuthChallengePayload>();
                    var challengeRes = deviceAuthService.HandleChallenge(challengeReq);
                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.DeviceAuthChallengeResult,
                        streamId: 0,
                        MirrorFrameFlags.Fin,
                        challengeRes));
                    break;

                case MirrorFrameType.DeviceAuthExchange:
                    var exchangeReq = frame.DecodeJsonPayload<DeviceAuthExchangePayload>();
                    var exchangeRes = deviceAuthService.HandleExchange(exchangeReq);
                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.DeviceAuthExchangeResult,
                        streamId: 0,
                        MirrorFrameFlags.Fin,
                        exchangeRes));
                    break;

                case MirrorFrameType.GrantSelfRevoke:
                    var selfRevokeReq = frame.DecodeJsonPayload<GrantSelfRevokePayload>();
                    var selfRevokeRes = deviceAuthService.HandleSelfRevoke(selfRevokeReq);
                    if (selfRevokeRes.Ok && !selfRevokeRes.AlreadyRevoked && !string.IsNullOrEmpty(selfRevokeRes.GrantId))
                    {
                        var aborted = executor.AbortStreamsByGrant(
                            selfRevokeRes.GrantId,
                            MirrorErrorCodes.DeviceRevoked,
                            "Device authorization was unbound by client.") +
                            fileTransferHandler.AbortStreamsByGrant(
                                selfRevokeRes.GrantId,
                                MirrorErrorCodes.DeviceRevoked,
                                "Device authorization was unbound by client.");
                        selfRevokeRes = selfRevokeRes with { ClosedStreams = aborted };

                        sender.TryEnqueueControl(MirrorFrame.CreateJson(
                            MirrorFrameType.GrantRevoked,
                            streamId: 0,
                            MirrorFrameFlags.Fin,
                            new GrantRevokedPayload
                            {
                                GrantId = selfRevokeRes.GrantId,
                                ClientDeviceId = selfRevokeReq.ClientDeviceId,
                            }));

                        eventSink.Emit(new MirrorLifecycleEvent
                        {
                            Event = "device_self_revoked",
                            AgentId = agentId,
                            Generation = generation,
                            ClientDeviceId = selfRevokeReq.ClientDeviceId,
                            GrantId = selfRevokeRes.GrantId,
                            Summary = $"abortedStreams={aborted}",
                        });

                        stderrWriter.WriteLine(
                            $"[mirror:self-revoked] Client '{selfRevokeReq.ClientDeviceId}' unbound grant '{selfRevokeRes.GrantId}' (localAbortedStreams={aborted}).");
                        stderrWriter.Flush();
                    }

                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.GrantSelfRevokeResult,
                        streamId: 0,
                        MirrorFrameFlags.Fin,
                        selfRevokeRes));
                    break;

                case MirrorFrameType.JobControl:
                    var jobReq = frame.DecodeJsonPayload<JobControlPayload>();
                    _ = Task.Run(async () =>
                    {
                        JobControlResultPayload jobRes;
                        try
                        {
                            var auth = executor.AuthorizeCredentials(jobReq.ClientDeviceId, jobReq.DeviceAuthToken);
                            if (!auth.IsAuthorized)
                            {
                                jobRes = new JobControlResultPayload
                                {
                                    RequestId = jobReq.RequestId ?? string.Empty,
                                    Ok = false,
                                    ErrorCode = auth.ErrorCode ?? MirrorErrorCodes.CallerAuthFailed,
                                    Message = auth.ErrorMessage ?? "Authorization failed.",
                                };
                            }
                            else
                            {
                                jobRes = await jobManager.HandleJobControlAsync(jobReq, sessionToken).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            jobRes = new JobControlResultPayload
                            {
                                RequestId = jobReq.RequestId ?? string.Empty,
                                Ok = false,
                                ErrorCode = MirrorErrorCodes.InternalError,
                                Message = $"Job control failed: {ex.Message}",
                            };
                        }

                        sender.TryEnqueueControl(MirrorFrame.CreateJson(
                            MirrorFrameType.JobControlResult,
                            streamId: 0,
                            MirrorFrameFlags.Fin,
                            jobRes));
                    }, CancellationToken.None);
                    break;

                case MirrorFrameType.ExecOpen:
                    var open = frame.DecodeJsonPayload<ExecOpenPayload>();
                    executor.HandleExecOpen(frame.StreamId, open);
                    break;

                case MirrorFrameType.StdinData:
                    executor.HandleStdinData(frame);
                    break;

                case MirrorFrameType.ExecSignal:
                    var signal = frame.DecodeJsonPayload<ExecSignalPayload>();
                    executor.HandleExecSignal(frame.StreamId, signal);
                    break;

                case MirrorFrameType.FileOpen:
                    var fileOpen = frame.DecodeJsonPayload<FileOpenPayload>();
                    fileTransferHandler.HandleFileOpen(frame.StreamId, fileOpen);
                    break;

                case MirrorFrameType.FileChunk:
                case MirrorFrameType.FileDone:
                    fileTransferHandler.HandleIncomingFrame(frame);
                    break;

                case MirrorFrameType.StreamWindow:
                    var window = frame.DecodeJsonPayload<StreamWindowPayload>();
                    if (!fileTransferHandler.TryHandleStreamWindow(frame.StreamId, window.DeltaBytes))
                    {
                        executor.HandleStreamWindow(frame.StreamId, window.DeltaBytes);
                    }

                    break;

                case MirrorFrameType.StreamReset:
                    StreamResetPayload? reset = null;
                    if (!frame.Payload.IsEmpty)
                    {
                        reset = frame.DecodeJsonPayload<StreamResetPayload>();
                    }

                    if (!fileTransferHandler.TryHandleStreamReset(frame.StreamId, reset))
                    {
                        executor.HandleStreamReset(frame.StreamId, reset);
                    }

                    break;
            }
        }
        catch (MirrorProtocolException ex)
        {
            stderrWriter.WriteLine($"[mirror:{ex.ErrorCode}] Ignoring malformed frame {frame.Type} on stream {frame.StreamId}: {ex.Message}");
            stderrWriter.Flush();
            if (frame.StreamId != 0)
            {
                sender.TryEnqueueControl(MirrorFrame.CreateJson(
                    MirrorFrameType.StreamReset,
                    frame.StreamId,
                    MirrorFrameFlags.Fin,
                    new StreamResetPayload
                    {
                        Code = MirrorErrorCodes.InvalidRequest,
                        Reason = ex.Message,
                    }));
            }
        }
    }

    private static (string Os, string Arch) DetectAgentPlatform()
    {
        try
        {
            return RelayPlatform.Resolve();
        }
        catch
        {
            var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
            var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            return (os, arch);
        }
    }

    internal static string? TryGetCurrentProcessStartTimeUtc()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var utcStart = DateTime.SpecifyKind(proc.StartTime.ToUniversalTime(), DateTimeKind.Utc);
            return new DateTimeOffset(utcStart, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    internal static string ResolveHostingMode(string? explicitOverride, string? envValue)
    {
        var candidate = NormalizeOptional(explicitOverride) ?? NormalizeOptional(envValue);
        if (candidate is null)
        {
            return ControlPlaneSchema.HostingModeForeground;
        }

        return candidate.ToLowerInvariant() switch
        {
            ControlPlaneSchema.HostingModeService => ControlPlaneSchema.HostingModeService,
            ControlPlaneSchema.HostingModeDetached => ControlPlaneSchema.HostingModeDetached,
            _ => ControlPlaneSchema.HostingModeForeground,
        };
    }

    internal static bool IsTransientTunnelException(Exception exception) =>
        exception is WebSocketException
            or MirrorProtocolException
            or OperationCanceledException
            or (IOException and not FileNotFoundException and not FileLoadException);

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private enum SessionOutcome
    {
        Disconnected,
        ConnectedThenDisconnected,
        AuthRejected,
        Cancelled,
        StoppedByOperator,
    }

    private sealed class TunnelLivenessState
    {
        private readonly Func<DateTimeOffset> _utcNow;
        private long _lastInboundMonoTicks;
        private long _lastInboundUtcTicks;
        private long _activePingSentMonoTicks;
        private long _activePingSequence;
        private int _timedOut;

        public TunnelLivenessState(
            Func<DateTimeOffset> utcNow,
            TimeSpan idlePingInterval,
            TimeSpan pingTimeout)
        {
            _utcNow = utcNow;
            IdlePingInterval = idlePingInterval;
            PingTimeout = pingTimeout;
            RecordInboundFrame();
        }

        public TimeSpan IdlePingInterval { get; }

        public TimeSpan PingTimeout { get; }

        public bool IsProbeInFlight => Volatile.Read(ref _activePingSentMonoTicks) != 0;

        public bool TimedOut => Volatile.Read(ref _timedOut) != 0;

        public void RecordInboundFrame()
        {
            Volatile.Write(ref _lastInboundMonoTicks, Stopwatch.GetTimestamp());
            Volatile.Write(ref _lastInboundUtcTicks, _utcNow().UtcTicks);
            Volatile.Write(ref _activePingSentMonoTicks, 0);
        }

        public bool ShouldSendProbe()
        {
            if (IdlePingInterval <= TimeSpan.Zero || IsProbeInFlight)
            {
                return false;
            }

            var monoElapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastInboundMonoTicks));
            var wallElapsedTicks = _utcNow().UtcTicks - Volatile.Read(ref _lastInboundUtcTicks);
            var wallElapsed = wallElapsedTicks > 0 ? TimeSpan.FromTicks(wallElapsedTicks) : TimeSpan.Zero;
            return monoElapsed >= IdlePingInterval || wallElapsed >= IdlePingInterval;
        }

        public long BeginProbe()
        {
            Volatile.Write(ref _activePingSentMonoTicks, Stopwatch.GetTimestamp());
            return Interlocked.Increment(ref _activePingSequence);
        }

        public bool IsProbeTimedOut(out double silentSeconds)
        {
            var sentTicks = Volatile.Read(ref _activePingSentMonoTicks);
            if (sentTicks == 0 || PingTimeout <= TimeSpan.Zero)
            {
                silentSeconds = 0;
                return false;
            }

            if (Stopwatch.GetElapsedTime(sentTicks) < PingTimeout)
            {
                silentSeconds = 0;
                return false;
            }

            var monoSec = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastInboundMonoTicks)).TotalSeconds;
            var wallTicks = _utcNow().UtcTicks - Volatile.Read(ref _lastInboundUtcTicks);
            var wallSec = wallTicks > 0 ? wallTicks / (double)TimeSpan.TicksPerSecond : 0;
            silentSeconds = Math.Max(monoSec, wallSec);
            return true;
        }

        public bool TryMarkTimedOut() => Interlocked.Exchange(ref _timedOut, 1) == 0;
    }
}
