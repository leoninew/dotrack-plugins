using System.Diagnostics;
using System.Net.WebSockets;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Relay;

/// <summary>
/// Structured outcome of an end-to-end <c>PING</c> probe over <c>/exec/v1?agent=&lt;id&gt;</c>.
/// </summary>
public sealed record MirrorPingOutcome
{
    /// <summary>Whether the <c>PING</c>/<c>PONG</c> exchange succeeded.</summary>
    public bool TransportOk { get; init; }

    /// <summary>Normalized relay base URL.</summary>
    public string RelayUrl { get; init; } = string.Empty;

    /// <summary>Resolved target agent ID.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Whether the target agent reported online.</summary>
    public bool AgentOnline { get; init; }

    /// <summary>Agent tunnel generation counter.</summary>
    public long Generation { get; init; }

    /// <summary>Relay-to-agent RTT reported in <c>PONG</c> (ms).</summary>
    public long RelayRttMs { get; init; }

    /// <summary>Measured end-to-end RTT from client to relay to agent and back (ms).</summary>
    public long EndToEndRttMs { get; init; }

    /// <summary>Client probe timestamp in Unix milliseconds.</summary>
    public long ClientTsMs { get; init; }

    /// <summary>Machine-readable error code when <see cref="TransportOk"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Human-readable diagnostic message when <see cref="TransportOk"/> is <see langword="false"/>.</summary>
    public string? Message { get; init; }

    /// <summary>Recommended CLI exit code (<c>0</c>, <c>130</c>, or <c>255</c>).</summary>
    public int ExitCode { get; init; }
}

/// <summary>
/// Reusable end-to-end <c>PING</c> probe service shared by <c>dotrack mirror ping</c>
/// and <c>dotrack mirror setup client</c>.
/// </summary>
public sealed class MirrorPingService(IMirrorWebSocketConnector webSocketConnector)
{
    private readonly IMirrorWebSocketConnector _webSocketConnector = webSocketConnector ?? throw new ArgumentNullException(nameof(webSocketConnector));

    /// <summary>
    /// Connects to <c>/exec/v1?agent=&lt;targetAgentId&gt;</c>, sends a <c>PING</c> frame,
    /// and measures end-to-end RTT until <c>PONG</c> arrives.
    /// </summary>
    public async Task<MirrorPingOutcome> ProbeAsync(
        Uri relayBaseUri,
        string targetAgentId,
        int timeoutSeconds = MirrorProtocolConstants.HeartbeatTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetAgentId);

        var normalizedRelayUrl = relayBaseUri.ToString().TrimEnd('/');
        var execWsUri = MirrorRelayEndpoint.BuildWebSocketUri(
            relayBaseUri,
            "/exec/v1",
            $"agent={Uri.EscapeDataString(targetAgentId)}");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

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
                return Failure(
                    normalizedRelayUrl,
                    targetAgentId,
                    MirrorErrorCodes.TunnelDisconnected,
                    "Relay closed the WebSocket connection before returning PONG.");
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
                return new MirrorPingOutcome
                {
                    TransportOk = true,
                    RelayUrl = normalizedRelayUrl,
                    AgentId = resolvedAgentId,
                    AgentOnline = pong.AgentOnline,
                    Generation = pong.Generation,
                    RelayRttMs = pong.RelayRttMs,
                    EndToEndRttMs = endToEndRttMs,
                    ClientTsMs = pong.ClientTsMs ?? clientTsMs,
                    ExitCode = ExitCodes.Success,
                };
            }

            if (frame.Type == MirrorFrameType.StreamReset)
            {
                var reset = frame.DecodeJsonPayload<StreamResetPayload>();
                var errorCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.InternalError : reset.Code;
                var reason = string.IsNullOrWhiteSpace(reset.Reason) ? "Target agent rejected ping probe." : reset.Reason;
                return Failure(normalizedRelayUrl, targetAgentId, errorCode, reason);
            }

            if (frame.Type == MirrorFrameType.AuthError)
            {
                var authError = frame.DecodeJsonPayload<AuthErrorPayload>();
                var errorCode = string.IsNullOrWhiteSpace(authError.Code) ? MirrorErrorCodes.AuthFailed : authError.Code;
                var reason = string.IsNullOrWhiteSpace(authError.Message) ? "Authentication failed." : authError.Message;
                return Failure(normalizedRelayUrl, targetAgentId, errorCode, reason);
            }

            return Failure(
                normalizedRelayUrl,
                targetAgentId,
                MirrorErrorCodes.InvalidRequest,
                $"Unexpected response frame type '{frame.Type}' during ping probe.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new MirrorPingOutcome
            {
                TransportOk = false,
                RelayUrl = normalizedRelayUrl,
                AgentId = targetAgentId,
                ErrorCode = "cancelled",
                Message = "Ping probe cancelled by user.",
                ExitCode = ExitCodes.Cancelled,
            };
        }
        catch (OperationCanceledException)
        {
            return Failure(
                normalizedRelayUrl,
                targetAgentId,
                MirrorErrorCodes.RelayUnreachable,
                $"Timed out after {timeoutSeconds}s waiting for PONG from '{targetAgentId}'.");
        }
        catch (MirrorProtocolException ex)
        {
            return Failure(normalizedRelayUrl, targetAgentId, ex.ErrorCode, ex.Message);
        }
        catch (WebSocketException ex)
        {
            return Failure(
                normalizedRelayUrl,
                targetAgentId,
                MirrorErrorCodes.TunnelDisconnected,
                $"WebSocket error probing '{targetAgentId}': {ex.Message}");
        }
    }

    private static MirrorPingOutcome Failure(string relayUrl, string targetAgentId, string errorCode, string message)
    {
        return new MirrorPingOutcome
        {
            TransportOk = false,
            RelayUrl = relayUrl,
            AgentId = targetAgentId,
            ErrorCode = errorCode,
            Message = MirrorErrorCodes.FormatTargetErrorMessage(errorCode, message, targetAgentId),
            ExitCode = MirrorProtocolConstants.ExitCodeTransportError,
        };
    }
}
