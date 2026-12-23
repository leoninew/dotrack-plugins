using System.Net.WebSockets;

namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Abstraction for opening a <see cref="MirrorWebSocketFrameChannel"/> to a relay WebSocket endpoint.
/// Enables deterministic unit testing and shared transport creation across <c>ping</c>, <c>agent</c>, and <c>exec</c>.
/// </summary>
public interface IMirrorWebSocketConnector
{
    /// <summary>
    /// Connects to <paramref name="endpoint"/> and returns a framed <see cref="MirrorWebSocketFrameChannel"/>.
    /// </summary>
    Task<MirrorWebSocketFrameChannel> ConnectAsync(
        Uri endpoint,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IMirrorWebSocketConnector"/> backed by <see cref="ClientWebSocket"/>.
/// </summary>
public sealed class ClientWebSocketConnector : IMirrorWebSocketConnector
{
    /// <inheritdoc />
    public async Task<MirrorWebSocketFrameChannel> ConnectAsync(
        Uri endpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatIntervalSeconds);
#if NET9_0_OR_GREATER
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds);
#endif

        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new MirrorWebSocketFrameChannel(socket, ownsWebSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
