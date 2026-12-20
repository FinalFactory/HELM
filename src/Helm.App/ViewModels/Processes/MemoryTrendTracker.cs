using Helm.Core.Processes;

// Next to the column catalog, in the view-model root namespace like the table that owns it.
namespace Helm.App.ViewModels;

/// <summary>
/// The memory trend of a process or an application: the direction (<see cref="ProcessTrend"/>), the private-memory
/// rate in bytes per second that decided it (NaN while unknown or new), the rate below which it reads steady, and how
/// many samples over which span it rests on.
/// </summary>
public readonly record struct MemoryTrendReading(ProcessTrend Trend, double BytesPerSecond,
    double ThresholdBytesPerSecond, int Samples, TimeSpan Span)
{
    /// <summary>Not known: the platform does not report private memory, or it is not tracked.</summary>
    public static MemoryTrendReading Unknown { get; } =
        new(ProcessTrend.Unknown, double.NaN, double.NaN, 0, TimeSpan.Zero);

    /// <summary>Has a direction (up, down or steady): enough samples of a known value.</summary>
    public bool IsKnown => Trend is ProcessTrend.Up or ProcessTrend.Down or ProcessTrend.Flat;
}

/// <summary>
/// Private-memory trends of processes (keyed by pid and start time) and applications (keyed by
/// <see cref="ProcessInfo.GroupKey"/>) over the last <see cref="Capacity"/> process samples. The trend is the
/// least-squares slope of private memory over time: growing or shrinking when the slope is above
/// <see cref="AbsoluteBytesPerSecond"/> and above <see cref="RelativePerMinute"/> of the private memory, and at least
/// <see cref="Significance"/> standard errors from zero (so allocator noise of a busy process reads steady while a
/// steady leak of 100 KiB/s reads growing). With fewer than <see cref="MinimumSamples"/> samples the trend is
/// <see cref="ProcessTrend.New"/>. An application's series is its members' total, so a process that starts or exits
/// moves the application's trend like it moves its memory. Entries of processes and applications that are gone are
/// dropped at the next sample, so memory is bounded by the processes alive. UI thread only.
/// </summary>
public sealed class MemoryTrendTracker
{
    /// <summary>Samples per series (about 8 s of history at the 2 s foreground interval).</summary>
    public const int Capacity = 5;

    /// <summary>Fewer samples than this read as <see cref="ProcessTrend.New"/>, without an arrow.</summary>
    public const int MinimumSamples = 3;

    /// <summary>Slopes below this (16 KiB/s, about 1 MiB per minute) read steady whatever the process's size.</summary>
    public const double AbsoluteBytesPerSecond = 16 * 1024;

    /// <summary>…and below this share of the private memory per minute (large processes move more in absolute terms).</summary>
    public const double RelativePerMinute = 0.0025;

    /// <summary>The slope must be this many standard errors from zero: a fit through noise reads steady.</summary>
    public const double Significance = 2;

    private readonly Series<(int ProcessId, long StartTimeTicks)> _processes = new();
    private readonly Series<string> _groups = new(StringComparer.Ordinal);
    private DateTimeOffset _origin;
    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private int _generation;

    /// <summary>Number of tracked processes plus applications (tests prove the bound).</summary>
    public int Count => _processes.Count + _groups.Count;

    /// <summary>
    /// Adds a process sample. The same snapshot again is ignored; an older one (the clock moved back) starts the
    /// series over; one without private memory clears everything (the trend is then unknown).
    /// </summary>
    public void Observe(ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if ((snapshot.Fields & ProcessFields.PrivateBytes) == 0 || snapshot.Time == DateTimeOffset.MinValue)
        {
            Clear();
            return;
        }

        if (snapshot.Time == _last)
        {
            return;
        }

        if (snapshot.Time < _last)
        {
            // The clock moved back: the old samples' times no longer compare, so the series start over.
            Clear();
        }

        if (_last == DateTimeOffset.MinValue)
        {
            _origin = snapshot.Time;
        }

        _last = snapshot.Time;
        var time = (snapshot.Time - _origin).TotalSeconds;
        var generation = ++_generation;
        // Indexed, not foreach: the list is an interface, whose enumerator would be allocated on every sample.
        var processes = snapshot.Processes;
        for (var i = 0; i < processes.Count; i++)
        {
            var process = processes[i];

            // An unreadable value (another user's process) is left out of the series and of its application's total.
            if (!process.Has(ProcessFields.PrivateBytes))
            {
                continue;
            }

            _processes.Accumulate((process.ProcessId, process.StartTimeTicks), process.PrivateBytes, generation);
            _groups.Accumulate(process.GroupKey, process.PrivateBytes, generation);
        }

        _processes.Commit(time, generation);
        _groups.Commit(time, generation);
    }

    /// <summary>The trend of one process.</summary>
    public MemoryTrendReading Process(ProcessInfo process)
    {
        ArgumentNullException.ThrowIfNull(process);
        return _processes.Read((process.ProcessId, process.StartTimeTicks));
    }

    /// <summary>The trend of an application: the total private memory of its processes.</summary>
    public MemoryTrendReading Group(string groupKey)
    {
        ArgumentNullException.ThrowIfNull(groupKey);
        return _groups.Read(groupKey);
    }

    public void Clear()
    {
        _processes.Clear();
        _groups.Clear();
        _last = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// The trend of a series of (seconds, bytes) samples, oldest first. Public for tests of the thresholds; the
    /// tracker reads its ring buffers through it.
    /// </summary>
    public static MemoryTrendReading Fit(ReadOnlySpan<double> seconds, ReadOnlySpan<double> bytes)
    {
        var n = Math.Min(seconds.Length, bytes.Length);
        if (n == 0)
        {
            return MemoryTrendReading.Unknown;
        }

        var span = TimeSpan.FromSeconds(seconds[n - 1] - seconds[0]);
        if (n < MinimumSamples)
        {
            return new MemoryTrendReading(ProcessTrend.New, double.NaN, double.NaN, n, span);
        }

        // Centred on the first sample so the squares of large byte counts keep their precision.
        double meanT = 0, meanV = 0;
        for (var i = 0; i < n; i++)
        {
            meanT += seconds[i] - seconds[0];
            meanV += bytes[i] - bytes[0];
        }

        meanT /= n;
        meanV /= n;
        double sxx = 0, sxy = 0;
        for (var i = 0; i < n; i++)
        {
            var dt = seconds[i] - seconds[0] - meanT;
            sxx += dt * dt;
            sxy += dt * (bytes[i] - bytes[0] - meanV);
        }

        if (sxx <= 0)
        {
            return new MemoryTrendReading(ProcessTrend.New, double.NaN, double.NaN, n, span);
        }

        var slope = sxy / sxx;
        double residuals = 0;
        for (var i = 0; i < n; i++)
        {
            var error = bytes[i] - bytes[0] - meanV - slope * (seconds[i] - seconds[0] - meanT);
            residuals += error * error;
        }

        var standardError = Math.Sqrt(residuals / (n - 2) / sxx);
        var threshold = Threshold(bytes[n - 1]);
        var magnitude = Math.Abs(slope);
        var trend = magnitude >= threshold && magnitude >= Significance * standardError
            ? slope > 0 ? ProcessTrend.Up : ProcessTrend.Down
            : ProcessTrend.Flat;
        return new MemoryTrendReading(trend, slope, threshold, n, span);
    }

    /// <summary>The slope (bytes per second) below which a process of <paramref name="privateBytes"/> reads steady.</summary>
    public static double Threshold(double privateBytes) =>
        Math.Max(AbsoluteBytesPerSecond,
            double.IsFinite(privateBytes) && privateBytes > 0 ? RelativePerMinute * privateBytes / 60 : 0);

    /// <summary>
    /// Ring buffers of (seconds, bytes) by key in flat arrays: slots are reused when a key goes away, so steady state
    /// allocates nothing; arrays grow only when more keys are alive than ever before.
    /// </summary>
    private sealed class Series<TKey>
        where TKey : notnull
    {
        private readonly Dictionary<TKey, int> _slots;
        private readonly Stack<int> _free = new();
        private readonly List<TKey> _gone = [];
        private double[] _seconds = new double[64 * Capacity];
        private double[] _bytes = new double[64 * Capacity];
        private double[] _pending = new double[64];
        private int[] _count = new int[64];
        private int[] _head = new int[64];
        private int[] _seen = new int[64];
        private int _used;

        public Series(IEqualityComparer<TKey>? comparer = null) => _slots = new Dictionary<TKey, int>(comparer);

        public int Count => _slots.Count;

        /// <summary>Adds <paramref name="bytes"/> to the key's value of this sample.</summary>
        public void Accumulate(TKey key, double bytes, int generation)
        {
            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = _free.Count > 0 ? _free.Pop() : NewSlot();
                _slots.Add(key, slot);
                _count[slot] = 0;
                _head[slot] = 0;
                _seen[slot] = 0;
            }

            if (_seen[slot] != generation)
            {
                _seen[slot] = generation;
                _pending[slot] = 0;
            }

            _pending[slot] += bytes;
        }

        /// <summary>Appends the accumulated values at <paramref name="seconds"/> and drops keys not seen this sample.</summary>
        public void Commit(double seconds, int generation)
        {
            _gone.Clear();
            foreach (var (key, slot) in _slots)
            {
                if (_seen[slot] != generation)
                {
                    _gone.Add(key);
                    continue;
                }

                var index = slot * Capacity + (_head[slot] + _count[slot]) % Capacity;
                if (_count[slot] == Capacity)
                {
                    index = slot * Capacity + _head[slot];
                    _head[slot] = (_head[slot] + 1) % Capacity;
                }
                else
                {
                    _count[slot]++;
                }

                _seconds[index] = seconds;
                _bytes[index] = _pending[slot];
            }

            foreach (var key in _gone)
            {
                _free.Push(_slots[key]);
                _slots.Remove(key);
            }
        }

        public MemoryTrendReading Read(TKey key)
        {
            if (!_slots.TryGetValue(key, out var slot) || _count[slot] == 0)
            {
                return MemoryTrendReading.Unknown;
            }

            Span<double> seconds = stackalloc double[Capacity];
            Span<double> bytes = stackalloc double[Capacity];
            var n = _count[slot];
            for (var i = 0; i < n; i++)
            {
                var index = slot * Capacity + (_head[slot] + i) % Capacity;
                seconds[i] = _seconds[index];
                bytes[i] = _bytes[index];
            }

            return Fit(seconds[..n], bytes[..n]);
        }

        public void Clear()
        {
            _slots.Clear();
            _free.Clear();
            _used = 0;
        }

        private int NewSlot()
        {
            if (_used == _count.Length)
            {
                var size = _count.Length * 2;
                Array.Resize(ref _seconds, size * Capacity);
                Array.Resize(ref _bytes, size * Capacity);
                Array.Resize(ref _pending, size);
                Array.Resize(ref _count, size);
                Array.Resize(ref _head, size);
                Array.Resize(ref _seen, size);
            }

            return _used++;
        }
    }
}
