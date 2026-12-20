using System.Diagnostics;

namespace Helm.Core.Sensors;

/// <summary>
/// Runs a <see cref="SensorSampler"/> on one dedicated background thread at a fixed cadence. The UI never calls
/// the OS; it reads what the sinks collected on this thread.
/// </summary>
/// <remarks>
/// <see cref="Start"/>, <see cref="Stop"/> and <see cref="Dispose"/> are thread-safe and may be called from any thread,
/// including from a sink on the sampling thread itself (then they only request the stop and return).
/// </remarks>
public sealed class SensorEngine : IDisposable
{
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _lifecycleLock = new();
    private Thread? _thread;
    private volatile bool _stopRequested;
    private long _intervalTicks;
    private int _sampleNowRequested;
    private bool _disposeRequested;
    private bool _disposeOnExit;
    private int _disposed;

    /// <param name="sampler">Sampler to drive; the engine owns and disposes it.</param>
    /// <param name="interval">Time between ticks.</param>
    public SensorEngine(SensorSampler sampler, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(sampler);
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, MinimumInterval);
        Sampler = sampler;
        // Set the field, not the property: the setter signals the wake event.
        _intervalTicks = interval.Ticks;
    }

    /// <summary>Shortest allowed <see cref="Interval"/>.</summary>
    public static TimeSpan MinimumInterval { get; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Shortest spacing between two ticks when <see cref="SampleNow"/> cuts a wait short. Rates and CPU shares over
    /// a few milliseconds are noise (Windows CPU times advance in 15.6 ms steps), so an on-demand tick waits at least
    /// this long after the previous one.
    /// </summary>
    public static TimeSpan MinimumOnDemandSpacing { get; } = TimeSpan.FromMilliseconds(250);

    public SensorSampler Sampler { get; }

    /// <summary>
    /// Time between ticks. Can be changed while running (for example fast while a UI is connected, slow in the
    /// background); the change re-plans the current wait and never causes an extra tick.
    /// </summary>
    public TimeSpan Interval
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _intervalTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, MinimumInterval);
            Volatile.Write(ref _intervalTicks, value.Ticks);
            _wake.Set();
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _thread is not null && !_stopRequested;
            }
        }
    }

    /// <summary>Last unexpected error of the sampling loop itself (provider and sink errors are handled per provider).</summary>
    public string? LastError { get; private set; }

    /// <summary>Starts sampling. Waits for a stop still in progress on another thread; does nothing if running.</summary>
    /// <exception cref="InvalidOperationException">Called from the sampling thread while it is stopping.</exception>
    public void Start()
    {
        while (true)
        {
            Thread? stopping;
            lock (_lifecycleLock)
            {
                ObjectDisposedException.ThrowIf(_disposeRequested, this);
                if (_thread is null)
                {
                    _stopRequested = false;
                    _thread = new Thread(Run)
                    {
                        IsBackground = true,
                        Name = "HELM sampler",
                    };
                    _thread.Start();
                    return;
                }

                if (!_stopRequested)
                {
                    return;
                }

                if (Thread.CurrentThread == _thread)
                {
                    throw new InvalidOperationException("The sampling thread cannot restart itself while it is stopping.");
                }

                stopping = _thread;
            }

            // Never join while holding the lock: the stopping thread may need it (a sink calling Stop).
            stopping.Join();
            ClearThread(stopping);
        }
    }

    /// <summary>
    /// Stops the sampling thread and waits for the current tick to finish. Called from the sampling thread (a sink),
    /// it only requests the stop and returns.
    /// </summary>
    public void Stop()
    {
        Thread? thread;
        lock (_lifecycleLock)
        {
            thread = _thread;
            if (thread is null)
            {
                return;
            }

            if (!_disposeRequested)
            {
                // After a Dispose the wake event may already be released; the stop is requested anyway.
                _stopRequested = true;
                _wake.Set();
            }

            if (Thread.CurrentThread == thread)
            {
                return;
            }
        }

        thread.Join();
        ClearThread(thread);
    }

    /// <summary>Takes the next sample now instead of waiting for the interval (for example "that was slow just now").</summary>
    public void SampleNow()
    {
        Volatile.Write(ref _sampleNowRequested, 1);
        _wake.Set();
    }

    /// <summary>
    /// Stops sampling and disposes the sampler (and with it the providers). Called from the sampling thread, the
    /// disposal happens when the current tick has finished.
    /// </summary>
    public void Dispose()
    {
        Thread? thread;
        lock (_lifecycleLock)
        {
            if (_disposeRequested)
            {
                return;
            }

            _disposeRequested = true;
            _stopRequested = true;
            _wake.Set();
            thread = _thread;
            if (thread is not null && Thread.CurrentThread == thread)
            {
                // Joining itself would deadlock: Run() disposes after its loop ends.
                Volatile.Write(ref _disposeOnExit, true);
                return;
            }
        }

        thread?.Join();
        if (thread is not null)
        {
            ClearThread(thread);
        }

        DisposeCore();
    }

    private void ClearThread(Thread thread)
    {
        lock (_lifecycleLock)
        {
            if (_thread == thread)
            {
                _thread = null;
            }
        }
    }

    /// <summary>Releases the sampler once no tick can run any more. Idempotent.</summary>
    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Sampler.Dispose();
        _wake.Dispose();
    }

    private void Run()
    {
        while (!_stopRequested)
        {
            var tickStart = Stopwatch.GetTimestamp();
            // A request that arrived before or during this tick is served by this tick.
            Volatile.Write(ref _sampleNowRequested, 0);
            try
            {
                Sampler.SampleOnce();
            }
#pragma warning disable CA1031 // The collector must keep running; the error is surfaced through LastError.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LastError = $"{ex.GetType().Name}: {ex.Message}";
            }

            WaitForNextTick(tickStart);
        }

        // Dispose was requested from a sink on this thread: finish it here, after the last tick. Taking the lock is
        // safe: no thread holds it while joining.
        if (Volatile.Read(ref _disposeOnExit))
        {
            ClearThread(Thread.CurrentThread);
            DisposeCore();
        }
    }

    /// <summary>
    /// Waits until one interval after <paramref name="tickStart"/>. An interval change re-plans the wait;
    /// <see cref="SampleNow"/> ends it early, but never sooner than <see cref="MinimumOnDemandSpacing"/> after the
    /// previous tick. A tick that overran its interval is followed immediately by one tick, never by a burst.
    /// </summary>
    private void WaitForNextTick(long tickStart)
    {
        var onDemandEarliest = tickStart + ToStopwatchTicks(MinimumOnDemandSpacing);
        while (!_stopRequested)
        {
            var now = Stopwatch.GetTimestamp();
            var next = tickStart + ToStopwatchTicks(Interval);
            if (Volatile.Read(ref _sampleNowRequested) != 0)
            {
                next = Math.Min(next, onDemandEarliest);
            }

            if (now >= next)
            {
                return;
            }

            _wake.WaitOne(Stopwatch.GetElapsedTime(now, next));
        }
    }

    // Via double: Stopwatch.Frequency (1e9 on Unix) times TimeSpan ticks overflows long above ~15 minutes.
    private static long ToStopwatchTicks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);
}
