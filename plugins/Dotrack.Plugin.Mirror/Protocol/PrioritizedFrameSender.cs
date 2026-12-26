using System.Threading.Channels;

namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Outbound frame scheduler wrapping <see cref="MirrorWebSocketFrameChannel"/> with strict priority preemption:
/// control frames (<c>StreamID == 0</c>, <c>EXEC_SIGNAL</c>, <c>STREAM_WINDOW</c>, <c>STREAM_RESET</c>)
/// always preempt FIFO data frames (<c>EXEC_OPEN</c>, <c>EXEC_STARTED</c>, <c>STDIN/STDOUT/STDERR_DATA</c>, <c>EXEC_EXIT</c>).
/// </summary>
public sealed class PrioritizedFrameSender : IAsyncDisposable
{
    private readonly MirrorWebSocketFrameChannel _channel;
    private readonly TimeSpan _writeTimeout;
    private readonly Channel<MirrorFrame> _controlQueue;
    private readonly Channel<MirrorFrame> _dataQueue;
    private readonly SemaphoreSlim _itemAvailable = new(0);
    private readonly CancellationTokenSource _loopCts;
    private readonly Task _writerTask;
    private int _disposed;
    private int _completed;
    private int _dropDataFrames;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrioritizedFrameSender"/> class and starts the writer loop.
    /// </summary>
    public PrioritizedFrameSender(
        MirrorWebSocketFrameChannel channel,
        TimeSpan? writeTimeout = null,
        int dataQueueCapacity = 256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(dataQueueCapacity, 0);

        _channel = channel;
        _writeTimeout = writeTimeout ?? TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds);

        _controlQueue = Channel.CreateUnbounded<MirrorFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        _dataQueue = Channel.CreateBounded<MirrorFrame>(new BoundedChannelOptions(dataQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _writerTask = Task.Run(WriteLoopAsync);
    }

    /// <summary>
    /// Gets a task that completes when the writer loop exits (normally or due to write error/cancellation).
    /// </summary>
    public Task Completion => _writerTask;

    /// <summary>
    /// Enqueues a high-priority control frame without blocking data producers.
    /// </summary>
    public bool TryEnqueueControl(MirrorFrame frame)
    {
        if (Volatile.Read(ref _completed) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (_controlQueue.Writer.TryWrite(frame))
        {
            ReleaseSignalSafe();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Enqueues a high-priority control frame asynchronously.
    /// </summary>
    public ValueTask EnqueueControlAsync(MirrorFrame frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _completed) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            throw new OperationCanceledException("Frame sender has been closed.", cancellationToken);
        }

        if (_controlQueue.Writer.TryWrite(frame))
        {
            ReleaseSignalSafe();
            return ValueTask.CompletedTask;
        }

        throw new OperationCanceledException("Control queue is closed.", cancellationToken);
    }

    /// <summary>
    /// Enqueues a FIFO data frame, applying backpressure if the bounded data queue is full.
    /// </summary>
    public async ValueTask EnqueueDataAsync(MirrorFrame frame, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _completed) != 0 || Volatile.Read(ref _disposed) != 0)
        {
            throw new OperationCanceledException("Frame sender has been closed.", cancellationToken);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _loopCts.Token);
        try
        {
            await _dataQueue.Writer.WriteAsync(frame, linked.Token).ConfigureAwait(false);
            ReleaseSignalSafe();
        }
        catch (ChannelClosedException ex)
        {
            throw new OperationCanceledException("Data queue is closed.", ex, cancellationToken);
        }
    }

    /// <summary>
    /// Enqueues <paramref name="frame"/> onto the control or data queue according to <see cref="MirrorFrameTypeExtensions.IsControlPriority"/>.
    /// </summary>
    public ValueTask EnqueueAutoAsync(MirrorFrame frame, CancellationToken cancellationToken = default)
    {
        return frame.Type.IsControlPriority()
            ? EnqueueControlAsync(frame, cancellationToken)
            : EnqueueDataAsync(frame, cancellationToken);
    }

    /// <summary>
    /// Signals that no further frames will be enqueued and waits for queued frames to flush to the transport.
    /// </summary>
    public async Task CompleteAndDrainAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            _controlQueue.Writer.TryComplete();
            _dataQueue.Writer.TryComplete();
            ReleaseSignalSafe();
        }

        try
        {
            await _writerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Writer loop terminated due to internal cancellation.
        }
    }

    /// <summary>
    /// Signals that no further frames will be enqueued, skips any remaining data frames, and drains
    /// all pending control frames (such as <c>EXEC_SIGNAL</c> and <c>STREAM_RESET</c>) in FIFO order.
    /// </summary>
    public async Task CompleteControlOnlyAndDrainAsync(CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _dropDataFrames, 1);
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            _controlQueue.Writer.TryComplete();
            _dataQueue.Writer.TryComplete();
            ReleaseSignalSafe();
        }

        try
        {
            await _writerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Writer loop terminated due to internal cancellation.
        }
    }

    /// <summary>
    /// Immediately aborts the writer loop without waiting for pending queued frames.
    /// </summary>
    public void Abort()
    {
        Interlocked.Exchange(ref _completed, 1);
        _controlQueue.Writer.TryComplete();
        _dataQueue.Writer.TryComplete();
        try
        {
            _loopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private async Task WriteLoopAsync()
    {
        var token = _loopCts.Token;
        try
        {
            while (true)
            {
                // Always drain all ready control frames before sending a single data frame.
                if (_controlQueue.Reader.TryRead(out var controlFrame))
                {
                    await SendWithTimeoutAsync(controlFrame, token).ConfigureAwait(false);
                    continue;
                }

                if (Volatile.Read(ref _dropDataFrames) == 0 && _dataQueue.Reader.TryRead(out var dataFrame))
                {
                    await SendWithTimeoutAsync(dataFrame, token).ConfigureAwait(false);
                    continue;
                }

                if (_controlQueue.Reader.Completion.IsCompleted &&
                    (Volatile.Read(ref _dropDataFrames) != 0 || _dataQueue.Reader.Completion.IsCompleted))
                {
                    break;
                }

                await _itemAvailable.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown or abort.
        }
        catch
        {
            // Fault stops writer loop and propagates through Completion.
            Interlocked.Exchange(ref _completed, 1);
            _controlQueue.Writer.TryComplete();
            _dataQueue.Writer.TryComplete();
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _completed, 1);
            _controlQueue.Writer.TryComplete();
            _dataQueue.Writer.TryComplete();
        }
    }

    private async Task SendWithTimeoutAsync(MirrorFrame frame, CancellationToken token)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        writeCts.CancelAfter(_writeTimeout);
        await _channel.SendFrameAsync(frame, writeCts.Token).ConfigureAwait(false);
    }

    private void ReleaseSignalSafe()
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _itemAvailable.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Abort();
        try
        {
            await _writerTask.ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors during disposal.
        }

        _loopCts.Dispose();
        _itemAvailable.Dispose();
    }
}
