namespace Helm.Ipc.Server;

/// <summary>
/// What one client still has to receive. Ordered messages (replies, catalogs, settings, alerts) are kept in order
/// and never dropped; a client that lets them pile up past the byte limit is disconnected. Frames and process lists
/// are "latest wins": a slow client skips the ones it could not take, so the sampling side never waits and memory
/// stays bounded.
/// </summary>
/// <remarks>
/// Thread-safe: producers are the server's dispatcher and the client's request loop; the consumer is the client's
/// writer loop. Ordered messages always go out before a pending frame, so a frame never precedes the catalog it
/// belongs to.
/// </remarks>
internal sealed class SendQueue(long maxQueuedBytes) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Queue<byte[]> _ordered = new();
    private readonly SemaphoreSlim _signal = new(0);
    private byte[]? _frame;
    private byte[]? _processes;
    private long _queuedBytes;
    private bool _closed;

    /// <summary>Frames that were replaced before they could be sent (the client was slower than the sampling).</summary>
    public long DroppedFrames { get; private set; }

    /// <summary>Queues a message that must arrive. Returns false when the client is too far behind (disconnect it).</summary>
    public bool EnqueueOrdered(byte[] message)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return false;
            }

            if (_queuedBytes + message.Length > maxQueuedBytes)
            {
                return false;
            }

            _ordered.Enqueue(message);
            _queuedBytes += message.Length;
        }

        Wake();
        return true;
    }

    /// <summary>Replaces the pending frame.</summary>
    public void SetFrame(byte[] message)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            if (_frame is not null)
            {
                DroppedFrames++;
            }

            _frame = message;
        }

        Wake();
    }

    /// <summary>Replaces the pending process list.</summary>
    public void SetProcesses(byte[] message)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _processes = message;
        }

        Wake();
    }

    /// <summary>Waits for the next message; null when the queue was closed.</summary>
    public async ValueTask<byte[]?> TakeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_lock)
            {
                if (_closed)
                {
                    return null;
                }

                if (_ordered.TryDequeue(out var message))
                {
                    _queuedBytes -= message.Length;
                    return message;
                }

                if (_frame is { } frame)
                {
                    _frame = null;
                    return frame;
                }

                if (_processes is { } processes)
                {
                    _processes = null;
                    return processes;
                }
            }

            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Close()
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            _ordered.Clear();
            _frame = null;
            _processes = null;
        }

        Wake();
    }

    public void Dispose()
    {
        Close();
        _signal.Dispose();
    }

    /// <summary>
    /// Wakes the writer. The dispatcher may still hold a queue whose client just went away and disposed it; that
    /// wake-up is simply not needed any more.
    /// </summary>
    private void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
