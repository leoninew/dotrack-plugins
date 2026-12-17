using System.Buffers;
using System.Net.WebSockets;

namespace DotRack.Plugin.Mirror.Protocol;

/// <summary>
/// Reusable WebSocket binary frame reader and writer enforcing <c>mirror-v1</c> framing,
/// message size limits, and serialized writes. Shared by <c>mirror ping</c>, <c>mirror agent</c>, and <c>mirror exec</c>.
/// </summary>
public sealed class MirrorWebSocketFrameChannel : IAsyncDisposable, IDisposable
{
    private readonly WebSocket _webSocket;
    private readonly bool _ownsWebSocket;
    private readonly int _maxMessageSize;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _receiveLock = new(1, 1);
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorWebSocketFrameChannel"/> class.
    /// </summary>
    public MirrorWebSocketFrameChannel(
        WebSocket webSocket,
        bool ownsWebSocket = true,
        int maxMessageSize = MirrorProtocolConstants.MaxWsMessageSize)
    {
        ArgumentNullException.ThrowIfNull(webSocket);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageSize, MirrorProtocolConstants.HeaderSizeBytes);

        _webSocket = webSocket;
        _ownsWebSocket = ownsWebSocket;
        _maxMessageSize = maxMessageSize;
    }

    /// <summary>
    /// Gets the current state of the underlying <see cref="WebSocket"/>.
    /// </summary>
    public WebSocketState State => _webSocket.State;

    /// <summary>
    /// Gets the close status reported by the peer, if closed.
    /// </summary>
    public WebSocketCloseStatus? CloseStatus => _webSocket.CloseStatus;

    /// <summary>
    /// Gets the close status description reported by the peer, if closed.
    /// </summary>
    public string? CloseStatusDescription => _webSocket.CloseStatusDescription;

    /// <summary>
    /// Encodes and transmits a single <c>mirror-v1</c> frame as one WebSocket binary message.
    /// Safe to invoke concurrently from multiple tasks.
    /// </summary>
    public async Task SendFrameAsync(MirrorFrame frame, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var totalLength = MirrorProtocolConstants.HeaderSizeBytes + frame.Payload.Length;
        if (totalLength > _maxMessageSize)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.FrameTooLarge,
                $"Frame length {totalLength} exceeds maximum allowed WebSocket message size {_maxMessageSize}.");
        }

        var rented = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            var written = MirrorFrameCodec.Encode(frame, rented.AsSpan(0, totalLength));

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _webSocket
                    .SendAsync(
                        new ReadOnlyMemory<byte>(rented, 0, written),
                        WebSocketMessageType.Binary,
                        endOfMessage: true,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Receives the next complete WebSocket binary message and decodes it as a <see cref="MirrorFrame"/>.
    /// Returns <see langword="null"/> when the remote peer initiates a clean WebSocket close.
    /// </summary>
    public async Task<MirrorFrame?> ReceiveFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _receiveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var chunk = ArrayPool<byte>.Shared.Rent(Math.Min(16384, _maxMessageSize));
            try
            {
                var first = await _webSocket
                    .ReceiveAsync(chunk.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);

                if (first.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (first.MessageType != WebSocketMessageType.Binary)
                {
                    throw new MirrorProtocolException(
                        MirrorErrorCodes.InvalidRequest,
                        $"Expected WebSocket BinaryMessage for mirror-v1 frame, received {first.MessageType}.");
                }

                if (first.EndOfMessage)
                {
                    return MirrorFrameCodec.Decode(chunk.AsSpan(0, first.Count));
                }

                using var buffer = new MemoryStream(Math.Min(first.Count * 2, _maxMessageSize));
                buffer.Write(chunk, 0, first.Count);

                while (true)
                {
                    var next = await _webSocket
                        .ReceiveAsync(chunk.AsMemory(), cancellationToken)
                        .ConfigureAwait(false);

                    if (next.MessageType == WebSocketMessageType.Close)
                    {
                        return null;
                    }

                    if (next.MessageType != WebSocketMessageType.Binary)
                    {
                        throw new MirrorProtocolException(
                            MirrorErrorCodes.InvalidRequest,
                            $"Expected WebSocket BinaryMessage continuation, received {next.MessageType}.");
                    }

                    if (buffer.Length + next.Count > _maxMessageSize)
                    {
                        throw new MirrorProtocolException(
                            MirrorErrorCodes.FrameTooLarge,
                            $"Incoming WebSocket message exceeds maximum allowed size {_maxMessageSize} bytes.");
                    }

                    buffer.Write(chunk, 0, next.Count);

                    if (next.EndOfMessage)
                    {
                        break;
                    }
                }

                var assembled = buffer.TryGetBuffer(out var segment)
                    ? segment.AsSpan()
                    : buffer.ToArray().AsSpan();

                return MirrorFrameCodec.Decode(assembled);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }
        finally
        {
            _receiveLock.Release();
        }
    }

    /// <summary>
    /// Attempts to perform a graceful WebSocket close handshake without throwing if already closed or aborted.
    /// </summary>
    public async Task CloseGracefullyAsync(
        WebSocketCloseStatus closeStatus = WebSocketCloseStatus.NormalClosure,
        string? statusDescription = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_webSocket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_webSocket.State == WebSocketState.Open)
                {
                    await _webSocket
                        .CloseOutputAsync(closeStatus, statusDescription ?? string.Empty, cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (_webSocket.State == WebSocketState.CloseReceived)
                {
                    await _webSocket
                        .CloseAsync(closeStatus, statusDescription ?? string.Empty, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (WebSocketException)
        {
            // Peer already closed or reset the socket.
        }
        catch (OperationCanceledException)
        {
            // Caller cancelled during close handshake.
        }
        catch (ObjectDisposedException)
        {
            // Underlying socket already disposed.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsWebSocket)
        {
            _webSocket.Dispose();
        }

        _sendLock.Dispose();
        _receiveLock.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
