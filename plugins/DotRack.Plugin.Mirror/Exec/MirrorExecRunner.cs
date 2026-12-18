using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Abstractions.Security;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using DotRack.Plugin.Mirror.Security;

namespace DotRack.Plugin.Mirror.Exec;

/// <summary>
/// Parameters for executing a single remote command via <see cref="MirrorExecRunner"/>.
/// </summary>
public sealed record MirrorExecOptions
{
    /// <summary>Relay base URI (<c>http(s)://</c> or <c>ws(s)://</c>).</summary>
    public required Uri RelayBaseUri { get; init; }

    /// <summary>Validated target <c>agentId</c>.</summary>
    public required string TargetAgentId { get; init; }

    /// <summary>Optional caller authentication token forwarded opaquely to the target agent (Stage 1).</summary>
    public string? CallerToken { get; init; }

    /// <summary>When <see langword="true"/>, authenticates using Stage 2 Ed25519 device auth and cached grant tokens.</summary>
    public bool UseDeviceAuth { get; init; }

    /// <summary>Local client device identifier used when <see cref="UseDeviceAuth"/> is <see langword="true"/>.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Local Ed25519 private key seed (unpadded base64url) used for silent challenge signing.</summary>
    public string? DevicePrivateKeySeed { get; init; }

    /// <summary>Whether headless Unix hosts without a keyring may fall back to <c>0600</c> cache files.</summary>
    public bool AllowCleartextSecretFallback { get; init; }

    /// <summary>Non-empty remote command and arguments.</summary>
    public required IReadOnlyList<string> Argv { get; init; }

    /// <summary>Whether to execute via the remote platform shell.</summary>
    public bool Shell { get; init; }

    /// <summary>Optional remote working directory override.</summary>
    public string? Cwd { get; init; }

    /// <summary>Optional extra environment variables passed to the remote process.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Remote execution timeout in seconds (<c>&lt;= 0</c> uses agent default).</summary>
    public int TimeoutSeconds { get; init; }

    /// <summary>Whether to stream local standard input to the remote process.</summary>
    public bool HasStdin { get; init; }

    /// <summary>When <see langword="true"/>, bypasses JSON mode formatting and streams raw stdout/stderr bytes.</summary>
    public bool RawMode { get; init; }

    /// <summary>When <see langword="true"/>, negotiates Stage 3 X25519 + AES-256-GCM end-to-end payload encryption.</summary>
    public bool UseE2ee { get; init; }

    /// <summary>Optional pinned Ed25519 public key (base64url) of the target agent from <c>paired-targets.json</c> (Stage 4 anti-MITM).</summary>
    public string? PinnedAgentPublicKey { get; init; }

    /// <summary>Optional pinned Ed25519 device identifier of the target agent from <c>paired-targets.json</c> (Stage 4 anti-MITM).</summary>
    public string? PinnedAgentDeviceId { get; init; }

    /// <summary>When <see langword="true"/>, runs the command as a detached background job and returns immediately with <c>jobId</c>.</summary>
    public bool Detach { get; init; }

    /// <summary>Optional explicit request ID (auto-generated if omitted).</summary>
    public string? RequestId { get; init; }

    /// <summary>Grace period to wait for remote <c>EXEC_EXIT</c> after sending <c>SIGINT</c> on local cancellation.</summary>
    public TimeSpan CancelGracePeriod { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Connection handshake timeout.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds);

    /// <summary>Initial outbound stdin window in bytes.</summary>
    public int StreamWindowBytes { get; init; } = MirrorProtocolConstants.StreamWindowBytes;

    /// <summary>Inbound stdout/stderr window replenishment threshold in bytes.</summary>
    public int WindowReplenishThresholdBytes { get; init; } = MirrorProtocolConstants.WindowReplenishThresholdBytes;
}

/// <summary>
/// Structured JSON result emitted by <c>dotrack mirror exec --output json</c>.
/// </summary>
public sealed record MirrorExecJsonResult
{
    /// <summary>Whether the relay/agent transport completed normally and delivered <c>EXEC_EXIT</c>.</summary>
    public bool TransportOk { get; init; }

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Execution request identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Remote process exit code when <see cref="TransportOk"/> is <see langword="true"/>.</summary>
    public int? RemoteExitCode { get; init; }

    /// <summary>Execution duration in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Whether the remote process timed out.</summary>
    public bool TimedOut { get; init; }

    /// <summary>Whether the execution was cancelled.</summary>
    public bool Cancelled { get; init; }

    /// <summary>Captured remote standard output decoded as UTF-8.</summary>
    public string Stdout { get; init; } = string.Empty;

    /// <summary>Captured remote standard error decoded as UTF-8.</summary>
    public string Stderr { get; init; } = string.Empty;

    /// <summary>Canonical error code when transport failed or cancellation timed out.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Human-readable error description when transport failed or cancellation timed out.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Optional Stage 3 detached background job identifier returned when <c>--detach</c> is used.</summary>
    public string? JobId { get; init; }
}

/// <summary>
/// Client-side streaming execution engine for <c>dotrack mirror exec</c>.
/// Implements bidirectional binary streaming over <c>/exec/v1</c>, sliding-window flow control,
/// silent Stage 2 Ed25519 device authentication with cached token reuse and single auto-refresh,
/// graceful <c>Ctrl+C</c> signal forwarding, pure JSON output mode, and exact exit code propagation.
/// </summary>
public sealed class MirrorExecRunner
{
    private const uint CallerStreamId = 1;

    private readonly IMirrorWebSocketConnector _connector;
    private readonly IRelayHttpClient? _relayHttpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorExecRunner"/> class.
    /// </summary>
    public MirrorExecRunner(
        IMirrorWebSocketConnector connector,
        IRelayHttpClient? relayHttpClient = null)
    {
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
        _relayHttpClient = relayHttpClient;
    }

    /// <summary>
    /// Executes the remote command specified by <paramref name="options"/> against <paramref name="context"/>.
    /// </summary>
    public async Task<int> ExecuteAsync(
        MirrorExecOptions options,
        ICommandContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(context);

        var requestId = string.IsNullOrWhiteSpace(options.RequestId)
            ? $"req_{Guid.NewGuid():N}"[..20]
            : options.RequestId.Trim();

        var jsonMode = context.Format == OutputFormat.Json && !options.RawMode;
        var startedTimestamp = Stopwatch.GetTimestamp();

        if (!options.UseDeviceAuth)
        {
            var singleOutcome = await ExecuteSingleAttemptAsync(
                options,
                context,
                requestId,
                jsonMode,
                startedTimestamp,
                clientDeviceId: null,
                deviceAuthToken: null,
                allowSilentRetryOnAuthExpiry: false,
                cancellationToken).ConfigureAwait(false);
            return singleOutcome.ExitCode;
        }

        // Stage 2 silent device authentication flow: reuse cached grant token or challenge+exchange.
        var cacheKey = MirrorSecretKeys.BuildDeviceGrantTokenKey(options.TargetAgentId);
        var cachedToken = context.Secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey);
        var usedCachedToken = !string.IsNullOrEmpty(cachedToken);
        var activeToken = cachedToken;

        if (!usedCachedToken)
        {
            var authResult = await AuthenticateDeviceAsync(
                options,
                context,
                cacheKey,
                requestId,
                jsonMode,
                startedTimestamp,
                cancellationToken).ConfigureAwait(false);

            if (!authResult.Success)
            {
                return authResult.FailureExitCode;
            }

            activeToken = authResult.DeviceToken!;
        }

        var attempt = await ExecuteSingleAttemptAsync(
            options,
            context,
            requestId,
            jsonMode,
            startedTimestamp,
            options.ClientDeviceId,
            activeToken,
            allowSilentRetryOnAuthExpiry: usedCachedToken,
            cancellationToken).ConfigureAwait(false);

        if (attempt.ShouldClearCachedToken)
        {
            TryDeleteCachedToken(context.Secrets, cacheKey);
        }

        if (!attempt.ShouldRefreshAndRetry)
        {
            return attempt.ExitCode;
        }

        // Cached token expired or agent restarted: clear cache, silently challenge+exchange, and retry once.
        TryDeleteCachedToken(context.Secrets, cacheKey);

        var refreshResult = await AuthenticateDeviceAsync(
            options,
            context,
            cacheKey,
            requestId,
            jsonMode,
            startedTimestamp,
            cancellationToken).ConfigureAwait(false);

        if (!refreshResult.Success)
        {
            return refreshResult.FailureExitCode;
        }

        var retryAttempt = await ExecuteSingleAttemptAsync(
            options,
            context,
            requestId,
            jsonMode,
            startedTimestamp,
            options.ClientDeviceId,
            refreshResult.DeviceToken!,
            allowSilentRetryOnAuthExpiry: false,
            cancellationToken).ConfigureAwait(false);

        if (retryAttempt.ShouldClearCachedToken)
        {
            TryDeleteCachedToken(context.Secrets, cacheKey);
        }

        return retryAttempt.ExitCode;
    }

    private async Task<DeviceTokenAcquireResult> AuthenticateDeviceAsync(
        MirrorExecOptions options,
        ICommandContext context,
        string cacheKey,
        string requestId,
        bool jsonMode,
        long startedTimestamp,
        CancellationToken cancellationToken)
    {
        if (_relayHttpClient is null)
        {
            var code = EmitTransportError(
                context,
                jsonMode,
                options.TargetAgentId,
                requestId,
                ElapsedMs(startedTimestamp),
                MirrorErrorCodes.InternalError,
                "Relay HTTP client is not configured for device authentication.",
                [],
                []);
            return new DeviceTokenAcquireResult(false, null, code);
        }

        if (string.IsNullOrWhiteSpace(options.ClientDeviceId) || string.IsNullOrWhiteSpace(options.DevicePrivateKeySeed))
        {
            var code = EmitTransportError(
                context,
                jsonMode,
                options.TargetAgentId,
                requestId,
                ElapsedMs(startedTimestamp),
                MirrorErrorCodes.DeviceNotTrusted,
                "Local device identity or private key is missing. Run 'dotrack mirror device init' and 'dotrack mirror pair'.",
                [],
                []);
            return new DeviceTokenAcquireResult(false, null, code);
        }

        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        authCts.CancelAfter(options.ConnectTimeout);

        try
        {
            var challenge = await _relayHttpClient
                .RequestDeviceAuthChallengeAsync(
                    options.RelayBaseUri,
                    new DeviceAuthChallengeRequest
                    {
                        AgentId = options.TargetAgentId,
                        ClientDeviceId = options.ClientDeviceId,
                    },
                    authCts.Token)
                .ConfigureAwait(false);

            var canonical = Ed25519DeviceCrypto.BuildDeviceAuthMessage(
                options.TargetAgentId,
                options.ClientDeviceId,
                challenge.ChallengeId,
                challenge.Nonce);
            var signature = Ed25519DeviceCrypto.SignBase64Url(options.DevicePrivateKeySeed, canonical);

            var exchange = await _relayHttpClient
                .ExchangeDeviceAuthAsync(
                    options.RelayBaseUri,
                    new DeviceAuthExchangeRequest
                    {
                        AgentId = options.TargetAgentId,
                        ChallengeId = challenge.ChallengeId,
                        ClientDeviceId = options.ClientDeviceId,
                        Signature = signature,
                    },
                    authCts.Token)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(exchange.DeviceToken))
            {
                var code = EmitTransportError(
                    context,
                    jsonMode,
                    options.TargetAgentId,
                    requestId,
                    ElapsedMs(startedTimestamp),
                    MirrorErrorCodes.InvalidDeviceAuth,
                    "Relay returned an empty device authentication token.",
                    [],
                    []);
                return new DeviceTokenAcquireResult(false, null, code);
            }

            try
            {
                context.Secrets.SetSecret(
                    MirrorProtocolConstants.SecretStoreScope,
                    cacheKey,
                    exchange.DeviceToken,
                    new SecretStoreOptions { AllowClearTextFallback = options.AllowCleartextSecretFallback });
            }
            catch (SecretStoreException ex)
            {
                context.Output.WriteWarning($"[mirror:cache_warning] Could not cache device grant token in ISecretStore: {ex.Message}");
            }

            return new DeviceTokenAcquireResult(true, exchange.DeviceToken, ExitCodes.Success);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var code = EmitLocalCancel(context, jsonMode, options.TargetAgentId, requestId, ElapsedMs(startedTimestamp), [], []);
            return new DeviceTokenAcquireResult(false, null, code);
        }
        catch (OperationCanceledException)
        {
            var code = EmitTransportError(
                context,
                jsonMode,
                options.TargetAgentId,
                requestId,
                ElapsedMs(startedTimestamp),
                MirrorErrorCodes.RelayUnreachable,
                $"Timed out authenticating device '{options.ClientDeviceId}' against '{options.TargetAgentId}'.",
                [],
                []);
            return new DeviceTokenAcquireResult(false, null, code);
        }
        catch (RelayRequestException ex)
        {
            if (IsPermanentTrustFailure(ex.ErrorCode))
            {
                TryDeleteCachedToken(context.Secrets, cacheKey);
            }

            var code = EmitTransportError(
                context,
                jsonMode,
                options.TargetAgentId,
                requestId,
                ElapsedMs(startedTimestamp),
                ex.ErrorCode,
                ex.Message,
                [],
                []);
            return new DeviceTokenAcquireResult(false, null, code);
        }
    }

    private async Task<ExecAttemptOutcome> ExecuteSingleAttemptAsync(
        MirrorExecOptions options,
        ICommandContext context,
        string requestId,
        bool jsonMode,
        long startedTimestamp,
        string? clientDeviceId,
        string? deviceAuthToken,
        bool allowSilentRetryOnAuthExpiry,
        CancellationToken cancellationToken)
    {
        var execWsUri = MirrorRelayEndpoint.BuildWebSocketUri(
            options.RelayBaseUri,
            "/exec/v1",
            $"agent={Uri.EscapeDataString(options.TargetAgentId)}");

        MirrorWebSocketFrameChannel channel;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(options.ConnectTimeout);
            channel = await _connector.ConnectAsync(execWsUri, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExecAttemptOutcome.Completed(
                EmitLocalCancel(context, jsonMode, options.TargetAgentId, requestId, ElapsedMs(startedTimestamp), [], []));
        }
        catch (OperationCanceledException)
        {
            return ExecAttemptOutcome.Completed(
                EmitTransportError(
                    context,
                    jsonMode,
                    options.TargetAgentId,
                    requestId,
                    ElapsedMs(startedTimestamp),
                    MirrorErrorCodes.RelayUnreachable,
                    $"Timed out connecting to relay at '{execWsUri}'.",
                    [],
                    []));
        }
        catch (WebSocketException ex)
        {
            return ExecAttemptOutcome.Completed(
                EmitTransportError(
                    context,
                    jsonMode,
                    options.TargetAgentId,
                    requestId,
                    ElapsedMs(startedTimestamp),
                    MirrorErrorCodes.TunnelDisconnected,
                    $"Failed to connect to relay at '{execWsUri}': {ex.Message}",
                    [],
                    []));
        }

        await using (channel)
        {
            using var sessionCts = new CancellationTokenSource();
            using var stdinCts = new CancellationTokenSource();
            await using var sender = new PrioritizedFrameSender(channel, cancellationToken: sessionCts.Token);

            var sendWindow = new StreamSendWindow(options.StreamWindowBytes);
            var receiveWindow = new StreamReceiveWindow(options.WindowReplenishThresholdBytes);

            using var stdoutBuffer = jsonMode ? new MemoryStream() : null;
            using var stderrBuffer = jsonMode ? new MemoryStream() : null;

            Stream? rawStdout = null;
            Stream? rawStderr = null;
            if (!jsonMode)
            {
                context.Output.Flush();
                rawStdout = context.Streams.OpenStandardOutput();
                rawStderr = context.Streams.OpenStandardError();
            }

            MirrorE2eeSession? e2eeSession = null;
            try
            {
                if (options.UseE2ee && options.Detach)
                {
                    return ExecAttemptOutcome.Completed(
                        EmitTransportError(
                            context,
                            jsonMode,
                            options.TargetAgentId,
                            requestId,
                            ElapsedMs(startedTimestamp),
                            MirrorErrorCodes.InvalidRequest,
                            "--e2ee and --detach cannot be used together.",
                            [],
                            []));
                }

                X25519KeyPair? clientEphemeral = options.UseE2ee
                    ? MirrorE2eeSession.GenerateEphemeralKeyPair()
                    : null;

                var effectiveHasStdin = options.HasStdin && !options.Detach;

                // Send EXEC_OPEN first on the FIFO data queue (streamId = 1)
                var openFrame = MirrorFrame.CreateJson(
                    MirrorFrameType.ExecOpen,
                    CallerStreamId,
                    MirrorFrameFlags.None,
                    new ExecOpenPayload
                    {
                        AgentId = options.TargetAgentId,
                        RequestId = requestId,
                        CallerToken = options.UseDeviceAuth || string.IsNullOrEmpty(options.CallerToken) ? null : options.CallerToken,
                        ClientDeviceId = options.UseDeviceAuth ? clientDeviceId : null,
                        DeviceAuthToken = options.UseDeviceAuth ? deviceAuthToken : null,
                        Argv = options.Argv,
                        Shell = options.Shell,
                        Cwd = string.IsNullOrWhiteSpace(options.Cwd) ? null : options.Cwd.Trim(),
                        Env = options.Env is { Count: > 0 } ? options.Env : null,
                        TimeoutSec = options.TimeoutSeconds,
                        HasStdin = effectiveHasStdin,
                        E2ee = clientEphemeral is not null
                            ? new E2eeHandshakePayload
                            {
                                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                                EphemeralPublicKey = clientEphemeral.PublicKeyBase64Url,
                            }
                            : null,
                        Detach = options.Detach ? true : null,
                    });

                await sender.EnqueueDataAsync(openFrame, sessionCts.Token).ConfigureAwait(false);

                var localCancelTriggered = 0;

                using var cancelRegistration = cancellationToken.Register(() =>
                {
                    if (Interlocked.Exchange(ref localCancelTriggered, 1) != 0)
                    {
                        return;
                    }

                    try
                    {
                        stdinCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already disposed.
                    }

                    sendWindow.Abort();

                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.ExecSignal,
                        CallerStreamId,
                        MirrorFrameFlags.None,
                        new ExecSignalPayload { Signal = MirrorProtocolConstants.SignalInt }));

                    try
                    {
                        sessionCts.CancelAfter(options.CancelGracePeriod);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already disposed.
                    }
                });

                // When E2EE is enabled, defer starting PumpStdinAsync until EXEC_STARTED.e2ee completes the handshake.
                var stdinTask = effectiveHasStdin && !options.UseE2ee
                    ? PumpStdinAsync(context.Streams, sender, sendWindow, e2eeSession: null, stdinCts.Token)
                    : Task.CompletedTask;

                ExecExitPayload? remoteExit = null;
                string? detachedJobId = null;
                string? transportErrorCode = null;
                string? transportErrorMessage = null;
                MirrorFrame? pendingClientResetFrame = null;
                var sawAnyOutputOrStart = false;

                try
                {
                    while (!sessionCts.Token.IsCancellationRequested)
                    {
                        var incoming = await channel.ReceiveFrameAsync(sessionCts.Token).ConfigureAwait(false);
                        if (incoming is null)
                        {
                            transportErrorCode = MirrorErrorCodes.TunnelDisconnected;
                            transportErrorMessage = "Relay closed the execution stream before EXEC_EXIT was received.";
                            break;
                        }

                        var frame = incoming.Value;
                        switch (frame.Type)
                        {
                            case MirrorFrameType.ExecStarted:
                                sawAnyOutputOrStart = true;
                                var startedPayload = frame.Payload.IsEmpty
                                    ? null
                                    : frame.DecodeJsonPayload<ExecStartedPayload>();

                                if (!string.IsNullOrWhiteSpace(startedPayload?.JobId))
                                {
                                    detachedJobId = startedPayload.JobId;
                                }

                                if (options.UseE2ee)
                                {
                                    if (startedPayload?.E2ee is null)
                                    {
                                        transportErrorCode = MirrorErrorCodes.E2eeHandshakeFailed;
                                        transportErrorMessage = "Target agent did not return an E2EE handshake payload in EXEC_STARTED.";
                                        pendingClientResetFrame = CreateStreamResetFrame(transportErrorCode, transportErrorMessage);
                                        break;
                                    }

                                    try
                                    {
                                        e2eeSession = MirrorE2eeSession.CreateForClient(
                                            requestId,
                                            options.TargetAgentId,
                                            clientEphemeral!,
                                            startedPayload.E2ee,
                                            options.PinnedAgentPublicKey,
                                            options.PinnedAgentDeviceId);
                                    }
                                    catch (MirrorProtocolException ex)
                                    {
                                        transportErrorCode = ex.ErrorCode;
                                        transportErrorMessage = ex.Message;
                                        pendingClientResetFrame = CreateStreamResetFrame(transportErrorCode, transportErrorMessage);
                                        break;
                                    }

                                    if (effectiveHasStdin)
                                    {
                                        stdinTask = PumpStdinAsync(context.Streams, sender, sendWindow, e2eeSession, stdinCts.Token);
                                    }
                                }

                                break;

                            case MirrorFrameType.StdoutData:
                                sawAnyOutputOrStart = true;
                                {
                                    var wireLength = frame.Payload.Length;
                                    ReadOnlyMemory<byte> plainBytes;
                                    if (options.UseE2ee)
                                    {
                                        if (e2eeSession is null)
                                        {
                                            transportErrorCode = MirrorErrorCodes.E2eeHandshakeFailed;
                                            transportErrorMessage = "Received STDOUT_DATA before E2EE handshake completed.";
                                            pendingClientResetFrame = CreateStreamResetFrame(transportErrorCode, transportErrorMessage);
                                            break;
                                        }

                                        try
                                        {
                                            plainBytes = e2eeSession.DecryptFrame(frame);
                                        }
                                        catch (MirrorProtocolException ex)
                                        {
                                            transportErrorCode = ex.ErrorCode;
                                            transportErrorMessage = ex.Message;
                                            pendingClientResetFrame = CreateStreamResetFrame(transportErrorCode, transportErrorMessage);
                                            break;
                                        }
                                    }
                                    else
                                    {
                                        plainBytes = frame.Payload;
                                    }

                                    if (!plainBytes.IsEmpty)
                                    {
                                        if (jsonMode)
                                        {
                                            await stdoutBuffer!.WriteAsync(plainBytes, sessionCts.Token).ConfigureAwait(false);
                                        }
                                        else
                                        {
                                            await rawStdout!.WriteAsync(plainBytes, sessionCts.Token).ConfigureAwait(false);
                                            await rawStdout.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                                        }
                                    }

                                    if (wireLength > 0)
                                    {
                                        ReplenishIfNeeded(receiveWindow, wireLength, sender);
                                    }
                                }

                                break;

                            case MirrorFrameType.StderrData:
                                sawAnyOutputOrStart = true;
                                {
                                    var wireLength = frame.Payload.Length;
                                    ReadOnlyMemory<byte> plainBytes;
                                    if (options.UseE2ee)
                                    {
                                        if (e2eeSession is null)
                                        {
                                            transportErrorCode = MirrorErrorCodes.E2eeHandshakeFailed;
                                            transportErrorMessage = "Received STDERR_DATA before E2EE handshake completed.";
                                            pendingClientResetFrame = CreateStreamResetFrame(transportErrorCode, transportErrorMessage);
                                            break;
                                        }

                                        try
                                        {
                                            plainBytes = e2eeSession.DecryptFrame(frame);
                                        }
                                        catch (MirrorProtocolException ex)
                                        {
                                            transportErrorCode = ex.ErrorCode;
                                            transportErrorMessage = ex.Message;
                                            pendingClientResetFrame = CreateStreamResetFrame(transportErrorCode, transportErrorMessage);
                                            break;
                                        }
                                    }
                                    else
                                    {
                                        plainBytes = frame.Payload;
                                    }

                                    if (!plainBytes.IsEmpty)
                                    {
                                        if (jsonMode)
                                        {
                                            await stderrBuffer!.WriteAsync(plainBytes, sessionCts.Token).ConfigureAwait(false);
                                        }
                                        else
                                        {
                                            await rawStderr!.WriteAsync(plainBytes, sessionCts.Token).ConfigureAwait(false);
                                            await rawStderr.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                                        }
                                    }

                                    if (wireLength > 0)
                                    {
                                        ReplenishIfNeeded(receiveWindow, wireLength, sender);
                                    }
                                }

                                break;

                            case MirrorFrameType.StreamWindow:
                                var window = frame.DecodeJsonPayload<StreamWindowPayload>();
                                sendWindow.AddCredit(window.DeltaBytes);
                                break;

                            case MirrorFrameType.ExecExit:
                                remoteExit = frame.DecodeJsonPayload<ExecExitPayload>();
                                break;

                            case MirrorFrameType.StreamReset:
                                var reset = frame.Payload.IsEmpty
                                    ? new StreamResetPayload { Code = MirrorErrorCodes.InternalError, Reason = "Stream reset by peer." }
                                    : frame.DecodeJsonPayload<StreamResetPayload>();
                                transportErrorCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.InternalError : reset.Code;
                                transportErrorMessage = string.IsNullOrWhiteSpace(reset.Reason) ? "Execution stream was reset." : reset.Reason;
                                break;

                            case MirrorFrameType.AuthError:
                                var authErr = frame.DecodeJsonPayload<AuthErrorPayload>();
                                transportErrorCode = string.IsNullOrWhiteSpace(authErr.Code) ? MirrorErrorCodes.AuthFailed : authErr.Code;
                                transportErrorMessage = string.IsNullOrWhiteSpace(authErr.Message) ? "Authentication failed." : authErr.Message;
                                break;
                        }

                        if (remoteExit is not null || transportErrorCode is not null)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (Volatile.Read(ref localCancelTriggered) != 0)
                {
                    try
                    {
                        var resetFrame = MirrorFrame.CreateJson(
                            MirrorFrameType.StreamReset,
                            CallerStreamId,
                            MirrorFrameFlags.Fin,
                            new StreamResetPayload
                            {
                                Code = "cancelled",
                                Reason = "Local cancellation grace period expired.",
                            });
                        using var resetCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        await channel.SendFrameAsync(resetFrame, resetCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort reset frame.
                    }

                    await CleanupUplinkAsync(stdinCts, sendWindow, stdinTask, sender, channel, pendingClientResetFrame).ConfigureAwait(false);
                    return ExecAttemptOutcome.Completed(
                        EmitLocalCancel(
                            context,
                            jsonMode,
                            options.TargetAgentId,
                            requestId,
                            ElapsedMs(startedTimestamp),
                            stdoutBuffer?.ToArray() ?? [],
                            stderrBuffer?.ToArray() ?? []));
                }
                catch (MirrorProtocolException ex)
                {
                    transportErrorCode = ex.ErrorCode;
                    transportErrorMessage = ex.Message;
                }
                catch (WebSocketException ex)
                {
                    transportErrorCode = MirrorErrorCodes.TunnelDisconnected;
                    transportErrorMessage = $"WebSocket error during execution: {ex.Message}";
                }
                catch (IOException ex)
                {
                    transportErrorCode = MirrorErrorCodes.TunnelDisconnected;
                    transportErrorMessage = $"I/O error during execution: {ex.Message}";
                }

                await CleanupUplinkAsync(stdinCts, sendWindow, stdinTask, sender, channel, pendingClientResetFrame).ConfigureAwait(false);

                if (remoteExit is not null)
                {
                    var exitCode = Math.Clamp(remoteExit.ExitCode, 0, 255);
                    if (jsonMode)
                    {
                        context.Output.WriteJson(new MirrorExecJsonResult
                        {
                            TransportOk = true,
                            AgentId = options.TargetAgentId,
                            RequestId = string.IsNullOrWhiteSpace(remoteExit.RequestId) ? requestId : remoteExit.RequestId,
                            RemoteExitCode = exitCode,
                            DurationMs = remoteExit.DurationMs >= 0 ? remoteExit.DurationMs : ElapsedMs(startedTimestamp),
                            TimedOut = remoteExit.TimedOut,
                            Cancelled = remoteExit.Cancelled,
                            Stdout = Encoding.UTF8.GetString(stdoutBuffer!.ToArray()),
                            Stderr = Encoding.UTF8.GetString(stderrBuffer!.ToArray()),
                            ErrorCode = null,
                            ErrorMessage = null,
                            JobId = detachedJobId,
                        });
                    }
                    else if (options.Detach && !string.IsNullOrWhiteSpace(detachedJobId))
                    {
                        context.Output.WriteResultLine($"Detached job started: {detachedJobId}");
                    }

                    return ExecAttemptOutcome.Completed(exitCode);
                }

                if (Volatile.Read(ref localCancelTriggered) != 0)
                {
                    return ExecAttemptOutcome.Completed(
                        EmitLocalCancel(
                            context,
                            jsonMode,
                            options.TargetAgentId,
                            requestId,
                            ElapsedMs(startedTimestamp),
                            stdoutBuffer?.ToArray() ?? [],
                            stderrBuffer?.ToArray() ?? []));
                }

                var effectiveErrorCode = transportErrorCode ?? MirrorErrorCodes.TunnelDisconnected;

                // If cached device token expired before remote execution started, refresh silently and retry once.
                if (allowSilentRetryOnAuthExpiry &&
                    !sawAnyOutputOrStart &&
                    IsRetryableDeviceTokenError(effectiveErrorCode))
                {
                    return ExecAttemptOutcome.RefreshAndRetry();
                }

                var shouldClearCache = options.UseDeviceAuth &&
                    (IsPermanentTrustFailure(effectiveErrorCode) || IsRetryableDeviceTokenError(effectiveErrorCode));

                var errExit = EmitTransportError(
                    context,
                    jsonMode,
                    options.TargetAgentId,
                    requestId,
                    ElapsedMs(startedTimestamp),
                    effectiveErrorCode,
                    transportErrorMessage ?? "Execution terminated unexpectedly.",
                    stdoutBuffer?.ToArray() ?? [],
                    stderrBuffer?.ToArray() ?? []);

                return ExecAttemptOutcome.Completed(errExit, shouldClearCache);
            }
            finally
            {
                e2eeSession?.Dispose();

                if (rawStdout is not null)
                {
                    await rawStdout.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    await rawStdout.DisposeAsync().ConfigureAwait(false);
                }

                if (rawStderr is not null)
                {
                    await rawStderr.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    await rawStderr.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static bool IsRetryableDeviceTokenError(string errorCode) =>
        string.Equals(errorCode, MirrorErrorCodes.DeviceTokenExpired, StringComparison.Ordinal) ||
        string.Equals(errorCode, MirrorErrorCodes.CallerAuthFailed, StringComparison.Ordinal);

    private static bool IsPermanentTrustFailure(string errorCode) =>
        string.Equals(errorCode, MirrorErrorCodes.DeviceRevoked, StringComparison.Ordinal) ||
        string.Equals(errorCode, MirrorErrorCodes.DeviceNotTrusted, StringComparison.Ordinal);

    private static void TryDeleteCachedToken(ISecretStore secrets, string cacheKey)
    {
        try
        {
            secrets.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey);
        }
        catch
        {
            // Best-effort cache cleanup.
        }
    }

    private static MirrorFrame CreateStreamResetFrame(string errorCode, string reason) =>
        MirrorFrame.CreateJson(
            MirrorFrameType.StreamReset,
            CallerStreamId,
            MirrorFrameFlags.Fin,
            new StreamResetPayload
            {
                Code = errorCode,
                Reason = reason,
            });

    private static async Task PumpStdinAsync(
        ICommandStreams streams,
        PrioritizedFrameSender sender,
        StreamSendWindow sendWindow,
        MirrorE2eeSession? e2eeSession,
        CancellationToken cancellationToken)
    {
        var maxPlaintextChunk = e2eeSession is not null
            ? MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes
            : MirrorProtocolConstants.MaxChunkBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(maxPlaintextChunk);
        try
        {
            await using var input = streams.OpenStandardInput();
            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await input
                        .ReadAsync(buffer.AsMemory(0, maxPlaintextChunk), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                var offset = 0;
                while (offset < read)
                {
                    var remaining = read - offset;
                    if (e2eeSession is not null)
                    {
                        var desiredPlain = Math.Min(remaining, MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes);
                        var grantedWire = await sendWindow
                            .AcquireAtLeastAsync(
                                MirrorProtocolConstants.E2eeFrameOverheadBytes + 1,
                                desiredPlain + MirrorProtocolConstants.E2eeFrameOverheadBytes,
                                cancellationToken)
                            .ConfigureAwait(false);

                        var plainLen = grantedWire - MirrorProtocolConstants.E2eeFrameOverheadBytes;
                        var encryptedFrame = e2eeSession.EncryptFrame(
                            MirrorFrameType.StdinData,
                            CallerStreamId,
                            buffer.AsSpan(offset, plainLen),
                            fin: false);
                        offset += plainLen;

                        await sender
                            .EnqueueDataAsync(encryptedFrame, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var granted = await sendWindow
                            .AcquireAsync(remaining, cancellationToken)
                            .ConfigureAwait(false);

                        var chunk = new byte[granted];
                        Buffer.BlockCopy(buffer, offset, chunk, 0, granted);
                        offset += granted;

                        await sender
                            .EnqueueDataAsync(
                                MirrorFrame.CreateBinary(MirrorFrameType.StdinData, CallerStreamId, chunk, fin: false),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                if (e2eeSession is not null)
                {
                    await sendWindow
                        .AcquireAtLeastAsync(
                            MirrorProtocolConstants.E2eeFrameOverheadBytes,
                            MirrorProtocolConstants.E2eeFrameOverheadBytes,
                            cancellationToken)
                        .ConfigureAwait(false);

                    var finFrame = e2eeSession.EncryptFrame(
                        MirrorFrameType.StdinData,
                        CallerStreamId,
                        ReadOnlySpan<byte>.Empty,
                        fin: true);
                    await sender
                        .EnqueueDataAsync(finFrame, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await sender
                        .EnqueueDataAsync(
                            MirrorFrame.CreateBinary(MirrorFrameType.StdinData, CallerStreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stream completed or cancelled.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ReplenishIfNeeded(
        StreamReceiveWindow receiveWindow,
        int consumedBytes,
        PrioritizedFrameSender sender)
    {
        var delta = receiveWindow.RecordConsumed(consumedBytes);
        if (delta > 0)
        {
            sender.TryEnqueueControl(MirrorFrame.CreateJson(
                MirrorFrameType.StreamWindow,
                CallerStreamId,
                MirrorFrameFlags.None,
                new StreamWindowPayload { DeltaBytes = delta }));
        }
    }

    private static async Task CleanupUplinkAsync(
        CancellationTokenSource stdinCts,
        StreamSendWindow sendWindow,
        Task stdinTask,
        PrioritizedFrameSender sender,
        MirrorWebSocketFrameChannel channel,
        MirrorFrame? finalResetFrame = null)
    {
        try
        {
            await stdinCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        sendWindow.Abort();

        try
        {
            await stdinTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            // Stdin read may still be blocked on redirected pipe; do not block process exit.
        }

        sender.Abort();
        try
        {
            await sender.Completion.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            // Sender stopped.
        }

        if (finalResetFrame is { } resetFrame)
        {
            try
            {
                using var resetCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await channel.SendFrameAsync(resetFrame, resetCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort final reset frame before closing channel.
            }
        }

        await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "exec complete", CancellationToken.None).ConfigureAwait(false);
    }

    private static int EmitTransportError(
        ICommandContext context,
        bool jsonMode,
        string agentId,
        string requestId,
        long durationMs,
        string errorCode,
        string errorMessage,
        byte[] stdoutBytes,
        byte[] stderrBytes)
    {
        var formattedMessage = MirrorErrorCodes.FormatTargetErrorMessage(errorCode, errorMessage, agentId);
        context.Output.WriteError($"[mirror:{errorCode}] {formattedMessage}");
        if (jsonMode)
        {
            context.Output.WriteJson(new MirrorExecJsonResult
            {
                TransportOk = false,
                AgentId = agentId,
                RequestId = requestId,
                RemoteExitCode = null,
                DurationMs = durationMs,
                TimedOut = false,
                Cancelled = false,
                Stdout = Encoding.UTF8.GetString(stdoutBytes),
                Stderr = Encoding.UTF8.GetString(stderrBytes),
                ErrorCode = errorCode,
                ErrorMessage = formattedMessage,
            });
        }

        return MirrorProtocolConstants.ExitCodeTransportError;
    }

    private static int EmitLocalCancel(
        ICommandContext context,
        bool jsonMode,
        string agentId,
        string requestId,
        long durationMs,
        byte[] stdoutBytes,
        byte[] stderrBytes)
    {
        const string message = "Local cancellation grace period expired before remote process exited.";
        context.Output.WriteError($"[mirror:cancelled] {message}");
        if (jsonMode)
        {
            context.Output.WriteJson(new MirrorExecJsonResult
            {
                TransportOk = false,
                AgentId = agentId,
                RequestId = requestId,
                RemoteExitCode = null,
                DurationMs = durationMs,
                TimedOut = false,
                Cancelled = true,
                Stdout = Encoding.UTF8.GetString(stdoutBytes),
                Stderr = Encoding.UTF8.GetString(stderrBytes),
                ErrorCode = "cancelled",
                ErrorMessage = message,
            });
        }

        return MirrorProtocolConstants.ExitCodeCancelled;
    }

    private static long ElapsedMs(long startedTimestamp)
    {
        return Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds));
    }

    private readonly record struct DeviceTokenAcquireResult(
        bool Success,
        string? DeviceToken,
        int FailureExitCode);

    private readonly record struct ExecAttemptOutcome(
        int ExitCode,
        bool ShouldRefreshAndRetry,
        bool ShouldClearCachedToken)
    {
        public static ExecAttemptOutcome Completed(int exitCode, bool clearCachedToken = false) =>
            new(exitCode, ShouldRefreshAndRetry: false, ShouldClearCachedToken: clearCachedToken);

        public static ExecAttemptOutcome RefreshAndRetry() =>
            new(MirrorProtocolConstants.ExitCodeTransportError, ShouldRefreshAndRetry: true, ShouldClearCachedToken: true);
    }
}
