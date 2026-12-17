using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;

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

    /// <summary>Optional caller authentication token forwarded opaquely to the target agent.</summary>
    public string? CallerToken { get; init; }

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
}

/// <summary>
/// Client-side streaming execution engine for <c>dotrack mirror exec</c>.
/// Implements bidirectional binary streaming over <c>/exec/v1</c>, sliding-window flow control,
/// graceful <c>Ctrl+C</c> signal forwarding, pure JSON output mode, and exact exit code propagation.
/// </summary>
public sealed class MirrorExecRunner
{
    private const uint CallerStreamId = 1;

    private readonly IMirrorWebSocketConnector _connector;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorExecRunner"/> class.
    /// </summary>
    public MirrorExecRunner(IMirrorWebSocketConnector connector)
    {
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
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
            return EmitLocalCancel(context, jsonMode, options.TargetAgentId, requestId, ElapsedMs(startedTimestamp), [], []);
        }
        catch (OperationCanceledException)
        {
            return EmitTransportError(
                context,
                jsonMode,
                options.TargetAgentId,
                requestId,
                ElapsedMs(startedTimestamp),
                MirrorErrorCodes.RelayUnreachable,
                $"Timed out connecting to relay at '{execWsUri}'.",
                [],
                []);
        }
        catch (WebSocketException ex)
        {
            return EmitTransportError(
                context,
                jsonMode,
                options.TargetAgentId,
                requestId,
                ElapsedMs(startedTimestamp),
                MirrorErrorCodes.TunnelDisconnected,
                $"Failed to connect to relay at '{execWsUri}': {ex.Message}",
                [],
                []);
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

            try
            {
                // Send EXEC_OPEN first on the FIFO data queue (streamId = 1)
                var openFrame = MirrorFrame.CreateJson(
                    MirrorFrameType.ExecOpen,
                    CallerStreamId,
                    MirrorFrameFlags.None,
                    new ExecOpenPayload
                    {
                        AgentId = options.TargetAgentId,
                        RequestId = requestId,
                        CallerToken = string.IsNullOrEmpty(options.CallerToken) ? null : options.CallerToken,
                        Argv = options.Argv,
                        Shell = options.Shell,
                        Cwd = string.IsNullOrWhiteSpace(options.Cwd) ? null : options.Cwd.Trim(),
                        Env = options.Env is { Count: > 0 } ? options.Env : null,
                        TimeoutSec = options.TimeoutSeconds,
                        HasStdin = options.HasStdin,
                    });

                await sender.EnqueueDataAsync(openFrame, sessionCts.Token).ConfigureAwait(false);

                var localCancelTriggered = 0;

                using var cancelRegistration = cancellationToken.Register(() =>
                {
                    if (Interlocked.Exchange(ref localCancelTriggered, 1) != 0)
                    {
                        return;
                    }

                    // Stop streaming local stdin immediately
                    try
                    {
                        stdinCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already disposed.
                    }

                    sendWindow.Abort();

                    // Send high-priority EXEC_SIGNAL("SIGINT") to the remote process
                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.ExecSignal,
                        CallerStreamId,
                        MirrorFrameFlags.None,
                        new ExecSignalPayload { Signal = MirrorProtocolConstants.SignalInt }));

                    // Wait up to CancelGracePeriod (default 3s) for remote EXEC_EXIT before aborting locally
                    try
                    {
                        sessionCts.CancelAfter(options.CancelGracePeriod);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already disposed.
                    }
                });

                // Start optional stdin uplink pump
                var stdinTask = options.HasStdin
                    ? PumpStdinAsync(context.Streams, sender, sendWindow, stdinCts.Token)
                    : Task.CompletedTask;

                ExecExitPayload? remoteExit = null;
                string? transportErrorCode = null;
                string? transportErrorMessage = null;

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
                                // Acknowledged; continue streaming.
                                break;

                            case MirrorFrameType.StdoutData:
                                if (!frame.Payload.IsEmpty)
                                {
                                    if (jsonMode)
                                    {
                                        await stdoutBuffer!.WriteAsync(frame.Payload, sessionCts.Token).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await rawStdout!.WriteAsync(frame.Payload, sessionCts.Token).ConfigureAwait(false);
                                        await rawStdout.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                                    }

                                    ReplenishIfNeeded(receiveWindow, frame.Payload.Length, sender);
                                }

                                break;

                            case MirrorFrameType.StderrData:
                                if (!frame.Payload.IsEmpty)
                                {
                                    if (jsonMode)
                                    {
                                        await stderrBuffer!.WriteAsync(frame.Payload, sessionCts.Token).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await rawStderr!.WriteAsync(frame.Payload, sessionCts.Token).ConfigureAwait(false);
                                        await rawStderr.FlushAsync(sessionCts.Token).ConfigureAwait(false);
                                    }

                                    ReplenishIfNeeded(receiveWindow, frame.Payload.Length, sender);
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
                    // Grace period expired without receiving EXEC_EXIT: send STREAM_RESET and return 130.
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

                    await CleanupUplinkAsync(stdinCts, sendWindow, stdinTask, sender, channel).ConfigureAwait(false);
                    return EmitLocalCancel(
                        context,
                        jsonMode,
                        options.TargetAgentId,
                        requestId,
                        ElapsedMs(startedTimestamp),
                        stdoutBuffer?.ToArray() ?? [],
                        stderrBuffer?.ToArray() ?? []);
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

                await CleanupUplinkAsync(stdinCts, sendWindow, stdinTask, sender, channel).ConfigureAwait(false);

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
                        });
                    }

                    return exitCode;
                }

                if (Volatile.Read(ref localCancelTriggered) != 0)
                {
                    return EmitLocalCancel(
                        context,
                        jsonMode,
                        options.TargetAgentId,
                        requestId,
                        ElapsedMs(startedTimestamp),
                        stdoutBuffer?.ToArray() ?? [],
                        stderrBuffer?.ToArray() ?? []);
                }

                return EmitTransportError(
                    context,
                    jsonMode,
                    options.TargetAgentId,
                    requestId,
                    ElapsedMs(startedTimestamp),
                    transportErrorCode ?? MirrorErrorCodes.TunnelDisconnected,
                    transportErrorMessage ?? "Execution terminated unexpectedly.",
                    stdoutBuffer?.ToArray() ?? [],
                    stderrBuffer?.ToArray() ?? []);
            }
            finally
            {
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

    private static async Task PumpStdinAsync(
        ICommandStreams streams,
        PrioritizedFrameSender sender,
        StreamSendWindow sendWindow,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MirrorProtocolConstants.MaxChunkBytes);
        try
        {
            await using var input = streams.OpenStandardInput();
            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await input
                        .ReadAsync(buffer.AsMemory(0, MirrorProtocolConstants.MaxChunkBytes), cancellationToken)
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
                    var granted = await sendWindow
                        .AcquireAsync(read - offset, cancellationToken)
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

            if (!cancellationToken.IsCancellationRequested)
            {
                await sender
                    .EnqueueDataAsync(
                        MirrorFrame.CreateBinary(MirrorFrameType.StdinData, CallerStreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                        cancellationToken)
                    .ConfigureAwait(false);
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
        MirrorWebSocketFrameChannel channel)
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
        context.Output.WriteError($"[mirror:{errorCode}] {errorMessage}");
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
                ErrorMessage = errorMessage,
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
}
