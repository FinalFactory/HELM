namespace Helm.Ipc.Client;

/// <summary>
/// Raises a session's events on one dedicated background thread, in order. Keeps handlers off the receive thread,
/// so a handler that makes a synchronous call (which waits for the receive thread to deliver the reply) cannot
/// deadlock it.
/// </summary>
internal sealed class EventPump : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Queue<Action> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Thread _thread;
    private bool _disposed;

    public EventPump(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    /// <summary>Last exception thrown by an event handler, for diagnostics.</summary>
    public string? LastError { get; private set; }

    public void Post(Action action)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _queue.Enqueue(action);
        }

        _signal.Release();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _queue.Clear();
        }

        _signal.Release();
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    private void Run()
    {
        while (true)
        {
            _signal.Wait();
            Action? action;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                if (!_queue.TryDequeue(out action))
                {
                    continue;
                }
            }

            try
            {
                action();
            }
#pragma warning disable CA1031 // A failing handler must not stop later events; the error is kept for diagnostics.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
