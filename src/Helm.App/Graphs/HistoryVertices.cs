using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.Graphs;

/// <summary>One point of a graph line: a group of history buckets drawn at the centre of the time it covers.</summary>
/// <param name="X">Horizontal position, 0 = left edge (oldest), 1 = right edge (now).</param>
/// <param name="Min">Smallest sample in the group, NaN for a gap.</param>
/// <param name="Average">Mean of the bucket averages, NaN for a gap (the line breaks there).</param>
/// <param name="Max">Largest sample in the group, NaN for a gap.</param>
/// <param name="Time">The moment drawn at <paramref name="X"/>: the group's centre, or the centre of its data so far
/// for the newest group, which is still filling.</param>
/// <param name="Start">Start of the group in absolute time.</param>
/// <param name="Length">Length of the group: a whole number of buckets of one tier.</param>
public readonly record struct GraphVertex(double X, double Min, double Average, double Max, DateTimeOffset Time,
    DateTimeOffset Start, TimeSpan Length)
{
    public bool IsGap => double.IsNaN(Average);
}

/// <summary>
/// The vertices of a time graph: level-of-detail aggregation of the history, aligned to absolute time so that the line
/// does not change shape while time passes.
/// </summary>
/// <remarks>
/// <para>
/// The load walks from now towards older data. At each position the time one pixel covers there (<c>s</c>) picks the
/// tier (the coarsest whose resolution is at most <c>s</c>, never finer than the finest, and only one that still holds
/// that time) and the group size <c>G = resolution · 2^k</c>, the smallest such size of at least <c>s</c>. A group is
/// the set of buckets whose start lies in <c>[⌊t/G⌋·G, ⌊t/G⌋·G + G)</c>, counted from the history epoch
/// (<see cref="HistorySegments.EpochTicks"/>, where bucket numbering starts), so its content is fixed: as time passes
/// a group keeps its buckets and only slides left (its vertex sits at its centre). Only the newest group, still
/// filling, changes. Power-of-two groups nest, so moving to a coarser group keeps the boundaries; a group that would
/// straddle a boundary is split into the aligned pieces. Where the level of detail changes (a pixel now covers twice
/// as much, or a tier ages out) two groups merge into one: a local change, not a re-shaped line.
/// </para>
/// <para>
/// Reads go through <see cref="IHistoryReader.Read"/> once per run of groups of the same tier (one call per tier and
/// buffer, a few per load). A run whose answer is not exactly that tier's buckets (the reader's tiers moved on, or the
/// graph shows the past and the fine tiers no longer hold it) is read again group by group, and each group then
/// aggregates whatever buckets overlap it, as the reader's contract promises. Groups without data are gaps (NaN),
/// never zero. Reuses its buffers: reloading allocates only when the graph got wider.
/// </para>
/// </remarks>
public sealed class HistoryVertices
{
    private const int BufferLength = 512;
    private const int MaxTiers = 16;

    private readonly HistoryPoint[] _buffer = new HistoryPoint[BufferLength];
    private double[] _x = [];
    private double[] _min = [];
    private double[] _average = [];
    private double[] _max = [];
    private long[] _time = [];
    private long[] _start = [];
    private long[] _length = [];
    private int[] _tier = [];

    public int Count { get; private set; }

    /// <summary>Positions 0–1, ascending (oldest first).</summary>
    public ReadOnlySpan<double> X => _x.AsSpan(0, Count);

    /// <summary>Smallest sample per vertex, NaN for gaps.</summary>
    public ReadOnlySpan<double> Min => _min.AsSpan(0, Count);

    public ReadOnlySpan<double> Average => _average.AsSpan(0, Count);

    public ReadOnlySpan<double> Max => _max.AsSpan(0, Count);

    /// <summary>Largest maximum over all vertices, or NaN when every vertex is a gap.</summary>
    public double Peak { get; private set; } = double.NaN;

    /// <summary>How many times the last load called <see cref="IHistoryReader.Read"/>; for cost tests.</summary>
    public int ReadCalls { get; private set; }

    public GraphVertex this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
            return new GraphVertex(_x[index], _min[index], _average[index], _max[index],
                HistorySegments.ToTime(_time[index]), HistorySegments.ToTime(_start[index]),
                TimeSpan.FromTicks(_length[index]));
        }
    }

    public void Clear()
    {
        Count = 0;
        Peak = double.NaN;
        ReadCalls = 0;
    }

    /// <summary>Builds the vertices of <paramref name="axis"/> drawn <paramref name="width"/> pixels wide.</summary>
    /// <param name="history">The history to read.</param>
    /// <param name="sensor">The sensor to draw.</param>
    /// <param name="axis">The time axis.</param>
    /// <param name="now">The moment at the right edge.</param>
    /// <param name="width">Plot width in pixels; decides the level of detail.</param>
    public void Load(IHistoryReader history, SensorId sensor, TimeAxis axis, DateTimeOffset now, double width)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(axis);
        Clear();
        if (!(width >= 1) || !history.Contains(sensor))
        {
            return;
        }

        Plan(history.Tiers, axis, HistorySegments.ToEpochTicks(now), width);
        Fill(history, sensor, axis, HistorySegments.ToEpochTicks(now));
    }

    /// <summary>The vertex nearest to a horizontal position 0–1, or -1 when there is none.</summary>
    public int IndexAt(double x)
    {
        if (Count == 0)
        {
            return -1;
        }

        var index = Array.BinarySearch(_x, 0, Count, x);
        if (index >= 0)
        {
            return index;
        }

        var after = ~index;
        if (after == 0)
        {
            return 0;
        }

        if (after >= Count)
        {
            return Count - 1;
        }

        return x - _x[after - 1] <= _x[after] - x ? after - 1 : after;
    }

    /// <summary>
    /// Chooses the groups, newest first, then stores them oldest first. Pure arithmetic on ticks since the history
    /// epoch; reads nothing.
    /// </summary>
    private void Plan(IReadOnlyList<HistoryTier> tiers, TimeAxis axis, long now, double width)
    {
        var tierCount = Math.Clamp(tiers.Count, 1, MaxTiers);
        Span<long> resolution = stackalloc long[tierCount];
        Span<long> bound = stackalloc long[tierCount];
        if (tiers.Count == 0)
        {
            resolution[0] = TimeSpan.TicksPerSecond;
        }
        else
        {
            for (var t = 0; t < tierCount; t++)
            {
                resolution[t] = Math.Max(1, tiers[t].Resolution.Ticks);
            }
        }

        // Where each tier stops holding data, rounded up to the next tier's buckets so the hand-over is aligned. The
        // margin (2 % of the tier's reach plus a bucket of each) keeps clear of the exact edge, which moves with the
        // reader's own clock.
        for (var t = 0; t < tierCount - 1; t++)
        {
            var span = tiers[t].Span.Ticks;
            var reach = span - span / 50 - resolution[t] - resolution[t + 1];
            bound[t] = HistorySegments.CeilDiv(now - reach, resolution[t + 1]) * resolution[t + 1];
        }

        bound[tierCount - 1] = long.MinValue;

        var oldest = now - axis.Span.Ticks;
        var limit = (int)Math.Min(int.MaxValue / 2, Math.Ceiling(width) * 2 + 64);
        EnsureCapacity(limit);

        var current = Desired(0, resolution, bound, axis.SecondsPerUnit(0) / width * TimeSpan.TicksPerSecond, now + 1);
        var cursor = (HistorySegments.FloorDiv(now, resolution[current]) + 1) * resolution[current];
        var count = 0;
        while (cursor > oldest && count < limit)
        {
            var ageSeconds = Math.Max(0, (now - cursor) / (double)TimeSpan.TicksPerSecond);
            var perPixel = axis.SecondsPerUnit(ageSeconds) / width * TimeSpan.TicksPerSecond;
            var desired = Desired(current, resolution, bound, perPixel, cursor);
            long floor;
            if (desired == current || cursor % resolution[desired] == 0)
            {
                current = desired;
                floor = bound[current];
            }
            else
            {
                // Not on a boundary of the coarser tier yet: finish with the finest tier that still can, down to it.
                var bridge = desired - 1;
                while (bridge > current &&
                    (cursor % resolution[bridge] != 0 || cursor - resolution[bridge] < bound[bridge]))
                {
                    bridge--;
                }

                if (cursor - resolution[bridge] < bound[bridge])
                {
                    // Tiers that do not divide each other: accept one group that overlaps the previous one.
                    current = desired;
                    floor = bound[current];
                }
                else
                {
                    current = bridge;
                    floor = Math.Max(bound[current],
                        HistorySegments.FloorDiv(cursor, resolution[desired]) * resolution[desired]);
                }
            }

            var size = resolution[current];
            while (size < perPixel && size < long.MaxValue / 4)
            {
                size *= 2;
            }

            var start = HistorySegments.FloorDiv(cursor - 1, size) * size;
            while (start < floor && size > resolution[current])
            {
                size /= 2;
                start = HistorySegments.FloorDiv(cursor - 1, size) * size;
            }

            if (start < floor && floor < cursor)
            {
                start = floor;
            }

            _start[count] = start;
            _length[count] = cursor - start;
            _tier[count] = current;
            count++;
            cursor = start;
        }

        Count = count;
        _start.AsSpan(0, count).Reverse();
        _length.AsSpan(0, count).Reverse();
        _tier.AsSpan(0, count).Reverse();
    }

    /// <summary>
    /// The tier for a group ending at <paramref name="cursor"/>: the coarsest whose resolution is at most the time a
    /// pixel covers, never finer than <paramref name="current"/> (detail only decreases with age), and coarser still
    /// while the tier no longer holds a whole bucket there.
    /// </summary>
    private static int Desired(int current, ReadOnlySpan<long> resolution, ReadOnlySpan<long> bound, double perPixel,
        long cursor)
    {
        var desired = current;
        while (desired + 1 < resolution.Length && resolution[desired + 1] <= perPixel)
        {
            desired++;
        }

        while (desired + 1 < resolution.Length && cursor - resolution[desired] < bound[desired])
        {
            desired++;
        }

        return desired;
    }

    private void Fill(IHistoryReader history, SensorId sensor, TimeAxis axis, long now)
    {
        var tiers = history.Tiers;
        var peak = double.NaN;
        var i = 0;
        while (i < Count)
        {
            // A run of groups of one tier that fits the buffer: one read.
            var tier = _tier[i];
            var resolution = tiers.Count > 0 ? Math.Max(1, tiers[Math.Min(tier, tiers.Count - 1)].Resolution.Ticks)
                : TimeSpan.TicksPerSecond;
            var buckets = BucketCount(_length[i], resolution);
            var last = i;
            while (last + 1 < Count && _tier[last + 1] == tier &&
                buckets + BucketCount(_length[last + 1], resolution) <= BufferLength)
            {
                last++;
                buckets += BucketCount(_length[last], resolution);
            }

            var from = _start[i];
            var to = _start[last] + _length[last];
            var exact = false;
            if (buckets <= BufferLength)
            {
                ReadCalls++;
                var read = history.Read(sensor, HistorySegments.ToTime(from), HistorySegments.ToTime(to - 1),
                    TimeSpan.FromTicks(resolution), _buffer);
                exact = IsWholeTier(_buffer.AsSpan(0, read), from, to, resolution, now);
                if (exact)
                {
                    Distribute(_buffer.AsSpan(0, read), i, last);
                }
            }

            if (!exact)
            {
                for (var g = i; g <= last; g++)
                {
                    ReadGroup(history, sensor, g, resolution);
                }
            }

            // Background collection intentionally skips fine tiers. Missing fine buckets must not hide the
            // coarser measurements that are still present (also after switching back to foreground collection).
            FillMissing(history, sensor, i, last, tier);

            for (var g = i; g <= last; g++)
            {
                // The newest group is drawn at the centre of the data it has so far, never right of now.
                var end = Math.Min(_start[g] + _length[g], now);
                var center = end > _start[g] ? _start[g] + (end - _start[g]) / 2 : _start[g];
                _time[g] = center;
                _x[g] = axis.ToX((now - center) / (double)TimeSpan.TicksPerSecond);
                if (!double.IsNaN(_max[g]))
                {
                    peak = double.IsNaN(peak) ? _max[g] : Math.Max(peak, _max[g]);
                }
            }

            i = last + 1;
        }

        Peak = peak;
    }

    private void FillMissing(IHistoryReader history, SensorId sensor, int first, int last, int tier)
    {
        for (var coarser = tier + 1; coarser < history.Tiers.Count; coarser++)
        {
            var resolution = history.Tiers[coarser].Resolution.Ticks;
            var g = first;
            while (g <= last)
            {
                if (!double.IsNaN(_average[g]))
                {
                    g++;
                    continue;
                }

                var begin = g;
                while (g < last && double.IsNaN(_average[g + 1]) &&
                    BucketCount(_start[g + 1] + _length[g + 1] - _start[begin], resolution) < BufferLength)
                {
                    g++;
                }

                var end = _start[g] + _length[g];
                if (BucketCount(end - _start[begin], resolution) >= BufferLength)
                {
                    ReadGroup(history, sensor, begin, resolution);
                }
                else
                {
                    ReadCalls++;
                    var count = history.Read(sensor, HistorySegments.ToTime(_start[begin]),
                        HistorySegments.ToTime(end - 1), TimeSpan.FromTicks(resolution), _buffer);
                    for (var index = begin; index <= g; index++)
                    {
                        var accumulator = new Accumulator();
                        for (var p = 0; p < count; p++)
                        {
                            var start = HistorySegments.ToEpochTicks(_buffer[p].Time);
                            if (start < _start[index] + _length[index] && start + resolution > _start[index])
                            {
                                accumulator.Add(_buffer.AsSpan(p, 1));
                            }
                        }

                        Store(index, accumulator);
                    }
                }

                g++;
            }
        }
    }

    /// <summary>
    /// Whether a run's answer is exactly this tier's buckets: consecutive, aligned, inside <c>[from, to)</c>. The oldest
    /// end may be missing (the reader holds nothing older at this resolution, and a coarser tier would have answered
    /// with coarser, differently spaced buckets); the newest end only where it reaches now (no bucket exists yet).
    /// </summary>
    private static bool IsWholeTier(ReadOnlySpan<HistoryPoint> points, long from, long to, long resolution, long now)
    {
        if (points.IsEmpty)
        {
            return true;
        }

        var first = HistorySegments.ToEpochTicks(points[0].Time);
        if (first < from || HistorySegments.FloorDiv(first, resolution) * resolution != first)
        {
            return false;
        }

        for (var p = 1; p < points.Length; p++)
        {
            if (HistorySegments.ToEpochTicks(points[p].Time) != first + p * resolution)
            {
                return false;
            }
        }

        var end = first + points.Length * resolution;
        return end == to || (end < to && end > now);
    }

    /// <summary>Assigns consecutive buckets (oldest first) to the groups <paramref name="first"/>…<paramref name="last"/>.</summary>
    private void Distribute(ReadOnlySpan<HistoryPoint> points, int first, int last)
    {
        var p = 0;
        for (var g = first; g <= last; g++)
        {
            var end = _start[g] + _length[g];
            var begin = p;
            while (p < points.Length && HistorySegments.ToEpochTicks(points[p].Time) < end)
            {
                p++;
            }

            Aggregate(points[begin..p], g);
        }
    }

    /// <summary>
    /// Reads one group on its own, in buffer-sized pieces, and aggregates every bucket the reader returns for it
    /// (buckets of a coarser tier included: they overlap the group, which is all the contract promises).
    /// </summary>
    private void ReadGroup(IHistoryReader history, SensorId sensor, int index, long resolution)
    {
        var accumulator = new Accumulator();
        var end = _start[index] + _length[index];
        var piece = resolution * BufferLength;
        for (var from = _start[index]; from < end; from += piece)
        {
            ReadCalls++;
            var count = history.Read(sensor, HistorySegments.ToTime(from),
                HistorySegments.ToTime(Math.Min(end, from + piece) - 1), TimeSpan.FromTicks(resolution), _buffer);
            accumulator.Add(_buffer.AsSpan(0, count));
        }

        Store(index, accumulator);
    }

    private void Aggregate(ReadOnlySpan<HistoryPoint> points, int index)
    {
        var accumulator = new Accumulator();
        accumulator.Add(points);
        Store(index, accumulator);
    }

    private void Store(int index, in Accumulator accumulator)
    {
        if (accumulator.Samples == 0)
        {
            _min[index] = _average[index] = _max[index] = double.NaN;
            return;
        }

        _min[index] = accumulator.Min;
        _average[index] = accumulator.Sum / accumulator.Samples;
        _max[index] = accumulator.Max;
    }

    /// <summary>Min, mean of the averages and max over buckets; gaps are skipped.</summary>
    private struct Accumulator()
    {
        public double Min = double.PositiveInfinity;
        public double Max = double.NegativeInfinity;
        public double Sum;
        public int Samples;

        public void Add(ReadOnlySpan<HistoryPoint> points)
        {
            foreach (ref readonly var point in points)
            {
                if (point.IsGap)
                {
                    continue;
                }

                // A bucket may carry only an average (older formats); the band then collapses onto the line.
                Min = Math.Min(Min, double.IsNaN(point.Min) ? point.Average : point.Min);
                Max = Math.Max(Max, double.IsNaN(point.Max) ? point.Average : point.Max);
                Sum += point.Average;
                Samples++;
            }
        }
    }

    private static int BucketCount(long length, long resolution) =>
        (int)Math.Min(BufferLength + 1, HistorySegments.CeilDiv(length, resolution));

    private void EnsureCapacity(int count)
    {
        if (_x.Length >= count)
        {
            return;
        }

        _x = new double[count];
        _min = new double[count];
        _average = new double[count];
        _max = new double[count];
        _time = new long[count];
        _start = new long[count];
        _length = new long[count];
        _tier = new int[count];
    }
}
