using Avalonia.Threading;
using Helm.App.Diagnostics;

namespace Helm.App.ViewModels;

/// <summary>
/// Marshals session events (raised on the sampling thread) to the UI thread with at most one pending update: if
/// samples arrive faster than the UI drains them, they collapse into one update that reads the latest state.
/// </summary>
public sealed class UiCoalescer
{
    private readonly Action _update;
    private readonly Action<Action> _post;
    private readonly Action _run;
    private int _pending;

    /// <param name="update">Runs on the UI thread and reads the latest state.</param>
    /// <param name="post">Queues work on the UI thread; defaults to <see cref="Dispatcher.UIThread"/>.</param>
    public UiCoalescer(Action update, Action<Action>? post = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        _update = update;
        _post = post ?? PostToUiThread;
        _run = Run;
    }

    /// <summary>Requests an update. Thread-safe; does nothing while one is already queued.</summary>
    public void Request()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0)
        {
            _post(_run);
        }
    }

    private void Run()
    {
        // Cleared before the update, so a sample that arrives during it schedules the next one instead of being lost.
        Volatile.Write(ref _pending, 0);
        using var measure = PerfCounters.Start(PerfCounter.ViewModelUpdate);
        _update();
    }

    private static void PostToUiThread(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
}
