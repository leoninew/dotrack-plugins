namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Per-stream outbound sliding window credit tracker. Blocks producers when credits reach zero,
/// wakes them immediately on <c>STREAM_WINDOW</c> replenishment, and unblocks immediately on stream abort/reset.
/// </summary>
public sealed class StreamSendWindow
{
    private readonly object _gate = new();
    private long _availableBytes;
    private bool _aborted;
    private TaskCompletionSource<bool>? _waiter;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamSendWindow"/> class.
    /// </summary>
    public StreamSendWindow(int initialWindowBytes = MirrorProtocolConstants.StreamWindowBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialWindowBytes);
        _availableBytes = initialWindowBytes;
    }

    /// <summary>
    /// Gets the current number of available outbound bytes in the window.
    /// </summary>
    public long AvailableBytes
    {
        get
        {
            lock (_gate)
            {
                return _availableBytes;
            }
        }
    }

    /// <summary>
    /// Acquires between <c>1</c> and <paramref name="requestedBytes"/> of send credit (or returns <c>0</c> immediately
    /// when <paramref name="requestedBytes"/> is <c>0</c>). Throws <see cref="OperationCanceledException"/> if the stream
    /// is aborted or <paramref name="cancellationToken"/> fires while waiting.
    /// </summary>
    public ValueTask<int> AcquireAsync(int requestedBytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestedBytes);
        if (requestedBytes == 0)
        {
            return ValueTask.FromResult(0);
        }

        return AcquireAtLeastAsync(1, requestedBytes, cancellationToken);
    }

    /// <summary>
    /// Acquires between <paramref name="minimumBytes"/> and <paramref name="requestedBytes"/> of send credit,
    /// blocking until at least <paramref name="minimumBytes"/> are available (used by E2EE framing to guarantee
    /// room for the 24-byte overhead plus payload).
    /// </summary>
    public async ValueTask<int> AcquireAtLeastAsync(
        int minimumBytes,
        int requestedBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(requestedBytes, minimumBytes);

        while (true)
        {
            Task<bool> waitTask;
            lock (_gate)
            {
                if (_aborted)
                {
                    throw new OperationCanceledException("Stream send window was aborted.", cancellationToken);
                }

                if (_availableBytes >= minimumBytes)
                {
                    var granted = (int)Math.Min(_availableBytes, requestedBytes);
                    _availableBytes -= granted;
                    return granted;
                }

                _waiter ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _waiter.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds positive window credits received from a peer <c>STREAM_WINDOW</c> frame and wakes any blocked sender.
    /// </summary>
    public void AddCredit(int deltaBytes)
    {
        if (deltaBytes <= 0)
        {
            return;
        }

        TaskCompletionSource<bool>? toWake = null;
        lock (_gate)
        {
            if (_aborted)
            {
                return;
            }

            _availableBytes += deltaBytes;
            if (_waiter is not null)
            {
                toWake = _waiter;
                _waiter = null;
            }
        }

        toWake?.TrySetResult(true);
    }

    /// <summary>
    /// Permanently aborts the window and wakes any blocked sender immediately so reset/disconnect cannot deadlock.
    /// </summary>
    public void Abort()
    {
        TaskCompletionSource<bool>? toWake = null;
        lock (_gate)
        {
            _aborted = true;
            if (_waiter is not null)
            {
                toWake = _waiter;
                _waiter = null;
            }
        }

        toWake?.TrySetCanceled();
    }
}

/// <summary>
/// Per-stream inbound sliding window credit accumulator that triggers <c>STREAM_WINDOW</c> replenishment
/// once consumed bytes reach <see cref="ThresholdBytes"/>.
/// </summary>
public sealed class StreamReceiveWindow
{
    private readonly object _gate = new();
    private int _unackedBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamReceiveWindow"/> class.
    /// </summary>
    public StreamReceiveWindow(int thresholdBytes = MirrorProtocolConstants.WindowReplenishThresholdBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thresholdBytes);
        ThresholdBytes = thresholdBytes;
    }

    /// <summary>Gets the replenishment threshold in bytes.</summary>
    public int ThresholdBytes { get; }

    /// <summary>
    /// Records <paramref name="consumedBytes"/> delivered to the local consumer.
    /// Returns a positive <c>deltaBytes</c> to send in <c>STREAM_WINDOW</c> when the threshold is reached; otherwise <c>0</c>.
    /// </summary>
    public int RecordConsumed(int consumedBytes)
    {
        if (consumedBytes <= 0)
        {
            return 0;
        }

        lock (_gate)
        {
            _unackedBytes += consumedBytes;
            if (_unackedBytes >= ThresholdBytes)
            {
                var delta = _unackedBytes;
                _unackedBytes = 0;
                return delta;
            }

            return 0;
        }
    }
}
