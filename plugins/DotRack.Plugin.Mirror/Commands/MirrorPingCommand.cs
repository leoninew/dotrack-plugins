using System.Diagnostics;
using System.Net.WebSockets;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Sends an end-to-end <c>PING</c> probe over <c>/exec/v1?agent=&lt;id&gt;</c> and reports both end-to-end RTT and relay RTT.
/// </summary>
[Command("ping", Description = "Probe end-to-end connectivity and latency to a target agent via the relay.")]
public sealed class MirrorPingCommand(IMirrorWebSocketConnector webSocketConnector) : CommandBase<MirrorRootCommand>
{
    private readonly IMirrorWebSocketConnector _webSocketConnector = webSocketConnector ?? throw new ArgumentNullException(nameof(webSocketConnector));

    [Argument(0, "target", Description = "Target agent ID (overrides --target and mirror:defaultTarget).", Required = false)]
    public string? TargetArgument { get; set; }

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? TargetOption { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--timeout", Description = "Probe timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror ping", "--timeout");
        }

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror ping");

        var rawTarget = !string.IsNullOrWhiteSpace(TargetArgument)
            ? TargetArgument
            : !string.IsNullOrWhiteSpace(TargetOption)
                ? TargetOption
                : settings.DefaultTarget;

        var targetAgentId = AgentIdValidator.ValidateOrThrow(rawTarget, "mirror ping", "--target");

        var execWsUri = MirrorRelayEndpoint.BuildWebSocketUri(
            relayBaseUri,
            "/exec/v1",
            $"agent={Uri.EscapeDataString(targetAgentId)}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        try
        {
            await using var channel = await _webSocketConnector
                .ConnectAsync(execWsUri, timeoutCts.Token)
                .ConfigureAwait(false);

            var clientTsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var startedTimestamp = Stopwatch.GetTimestamp();

            var pingFrame = MirrorFrame.CreateJson(
                MirrorFrameType.Ping,
                streamId: 0,
                MirrorFrameFlags.Fin,
                new PingPayload
                {
                    AgentId = targetAgentId,
                    ClientTsMs = clientTsMs,
                });

            await channel.SendFrameAsync(pingFrame, timeoutCts.Token).ConfigureAwait(false);

            var responseFrame = await channel.ReceiveFrameAsync(timeoutCts.Token).ConfigureAwait(false);
            var endToEndRttMs = Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds));

            if (responseFrame is null)
            {
                WritePingError(
                    context,
                    relayBaseUri,
                    targetAgentId,
                    MirrorErrorCodes.TunnelDisconnected,
                    "Relay closed the WebSocket connection before returning PONG.");
                return MirrorProtocolConstants.ExitCodeTransportError;
            }

            var frame = responseFrame.Value;

            if (frame.Type == MirrorFrameType.Pong)
            {
                PongPayload pong;
                if (frame.Payload.IsEmpty)
                {
                    pong = new PongPayload
                    {
                        AgentId = targetAgentId,
                        AgentOnline = true,
                        Generation = 0,
                        RelayRttMs = 0,
                        ClientTsMs = clientTsMs,
                    };
                }
                else
                {
                    pong = frame.DecodeJsonPayload<PongPayload>();
                }

                await channel
                    .CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "ping complete", timeoutCts.Token)
                    .ConfigureAwait(false);

                var resolvedAgentId = string.IsNullOrWhiteSpace(pong.AgentId) ? targetAgentId : pong.AgentId;

                if (context.Format == OutputFormat.Json)
                {
                    context.Output.WriteJson(new
                    {
                        TransportOk = true,
                        RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                        AgentId = resolvedAgentId,
                        pong.AgentOnline,
                        pong.Generation,
                        pong.RelayRttMs,
                        EndToEndRttMs = endToEndRttMs,
                        ClientTsMs = pong.ClientTsMs ?? clientTsMs,
                    });
                }
                else
                {
                    context.Output.WriteResultLine(
                        $"pong from {resolvedAgentId}: online={pong.AgentOnline.ToString().ToLowerInvariant()} generation={pong.Generation} relayRtt={pong.RelayRttMs}ms rtt={endToEndRttMs}ms");
                }

                return ExitCodes.Success;
            }

            if (frame.Type == MirrorFrameType.StreamReset)
            {
                var reset = frame.DecodeJsonPayload<StreamResetPayload>();
                var errorCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.InternalError : reset.Code;
                var reason = string.IsNullOrWhiteSpace(reset.Reason) ? "Target agent rejected ping probe." : reset.Reason;
                WritePingError(context, relayBaseUri, targetAgentId, errorCode, reason);
                return MirrorProtocolConstants.ExitCodeTransportError;
            }

            if (frame.Type == MirrorFrameType.AuthError)
            {
                var authError = frame.DecodeJsonPayload<AuthErrorPayload>();
                var errorCode = string.IsNullOrWhiteSpace(authError.Code) ? MirrorErrorCodes.AuthFailed : authError.Code;
                var reason = string.IsNullOrWhiteSpace(authError.Message) ? "Authentication failed." : authError.Message;
                WritePingError(context, relayBaseUri, targetAgentId, errorCode, reason);
                return MirrorProtocolConstants.ExitCodeTransportError;
            }

            WritePingError(
                context,
                relayBaseUri,
                targetAgentId,
                MirrorErrorCodes.InvalidRequest,
                $"Unexpected response frame type '{frame.Type}' during ping probe.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }
        catch (OperationCanceledException)
        {
            WritePingError(
                context,
                relayBaseUri,
                targetAgentId,
                MirrorErrorCodes.RelayUnreachable,
                $"Timed out after {TimeoutSeconds}s waiting for PONG from '{targetAgentId}'.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
        catch (MirrorProtocolException ex)
        {
            WritePingError(context, relayBaseUri, targetAgentId, ex.ErrorCode, ex.Message);
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
        catch (WebSocketException ex)
        {
            WritePingError(
                context,
                relayBaseUri,
                targetAgentId,
                MirrorErrorCodes.TunnelDisconnected,
                $"WebSocket error probing '{targetAgentId}': {ex.Message}");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
    }

    private static void WritePingError(
        ICommandContext context,
        Uri relayBaseUri,
        string targetAgentId,
        string errorCode,
        string message)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = false,
                RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                AgentId = targetAgentId,
                ErrorCode = errorCode,
                Message = message,
            });
        }
    }
}
