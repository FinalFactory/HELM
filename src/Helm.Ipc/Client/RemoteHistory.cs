using System.Collections.Concurrent;
using System.Diagnostics;
using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Client;

/// <summary>
/// The collector's history, read through a client-side cache so a graph can call <see cref="Read"/> once per pixel
/// column on every sample without a round trip each time.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is cached.</b> For every sensor a view reads, the buckets of each tier that any read can still return:
/// from where that tier's segment starts (<see cref="HistorySegments.SegmentStart"/>) up to now. One request fetches
/// all tiers of a sensor the first time it is read. A read then assembles its answer from the cached tiers with the
/// store's own segment rules (<see cref="HistorySegments"/>), so it returns exactly what the collector would.
/// </para>
/// <para>
/// <b>Keeping it current.</b> After every frame the session asks, in one batch for all cached sensors, for each tier's
/// buckets from the newest cached one onwards (one or two per tier), and raises <c>SampleArrived</c> only once they
/// are in, so a graph never draws a frame ahead of its history. Sensors nobody read for <see cref="EvictAfter"/> are
/// dropped.
/// </para>
/// <para>
/// <b>Size limits.</b> Tiers may hold up to a million buckets each, far more than one message may carry. A tier's
/// request is split into chunks of at most <see cref="ChunkPoints"/> buckets, and the chunks are sent in requests of
/// at most <see cref="IpcProtocol.MaxHistoryPointsPerRequest"/> points, oldest first, so a large first fetch takes a
/// few round trips instead of being refused (which used to close the connection).
/// </para>
/// <para>Thread-safe. Reads and updates take one short lock per sensor.</para>
/// </remarks>
internal sealed class RemoteHistory : IHistoryReader
{
    public static readonly TimeSpan EvictAfter = TimeSpan.FromSeconds(30);

    /// <summary>Most buckets one entry asks for; larger tier ranges are split.</summary>
    public const int ChunkPoints = IpcProtocol.MaxHistoryPointsPerRequest / 4;

    /// <summary>A failed or timed-out first fetch is not retried sooner, so a stuck collector cannot stall every column.</summary>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(2);

    private readonly RemoteSession _session;
    private readonly MessageType _readType;
    private readonly ConcurrentDictionary<SensorId, SensorHistory> _sensors = new();
    private readonly ConcurrentDictionary<SensorId, (long At, (DateTimeOffset, DateTimeOffset)? Range)> _ranges = new();
    private HistoryTier[] _tiers = [];

    /// <param name="session">The connection.</param>
    /// <param name="readType">
    /// The batch read request: <see cref="MessageType.HistoryRead"/> for sensors, or another request with the same
    /// encoding (<see cref="MessageType.NetworkTrafficRead"/>).
    /// </param>
    public RemoteHistory(RemoteSession session, MessageType readType = MessageType.HistoryRead)
    {
        _session = session;
        _readType = readType;
    }

    /// <summary>The batch read request this cache uses.</summary>
    public MessageType ReadType => _readType;

    public IReadOnlyList<HistoryTier> Tiers => Volatile.Read(ref _tiers);

    private HistoryTier[] TierArray => Volatile.Read(ref _tiers);

    /// <summary>A new connection (or none): its tiers, and nothing cached from before.</summary>
    public void Reset(IReadOnlyList<HistoryTier> tiers)
    {
        Volatile.Write(ref _tiers, [.. tiers]);
        _sensors.Clear();
        _ranges.Clear();
    }

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination)
    {
        var tiers = TierArray;
        if (tiers.Length == 0 || destination.IsEmpty || newest < oldest || GetOrFetch(sensor, tiers) is not { } entry)
        {
            return 0;
        }

        var now = HistorySegments.ToEpochTicks(_session.Clock.GetUtcNow());
        return entry.Read(tiers, HistorySegments.FirstTier(tiers, resolution), now, HistorySegments.ToEpochTicks(oldest),
            HistorySegments.ToEpochTicks(newest), destination);
    }

    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor)
    {
        if (TierArray.Length == 0)
        {
            return null;
        }

        var now = Stopwatch.GetTimestamp();
        if (_ranges.TryGetValue(sensor, out var cached) && Stopwatch.GetElapsedTime(cached.At, now) < FailureBackoff)
        {
            return cached.Range;
        }

        var range = _session.TryCall(MessageType.HistoryRange, w => MessageCodec.WriteSensor(w, sensor),
            static (ref MessageReader r) => MessageCodec.ReadHistoryRange(ref r), out var result)
            ? result.Range
            : cached.Range;
        _ranges[sensor] = (now, range);
        return range;
    }

    public bool Contains(SensorId sensor) => TierArray is { Length: > 0 } tiers && GetOrFetch(sensor, tiers) is { Contains: true };

    /// <summary>
    /// The batch that brings every cached sensor up to date (each tier from its newest cached bucket), or null when
    /// nothing is cached. Evicts sensors nobody read lately; retries first fetches that failed. Called for one frame at
    /// a time (the session keeps at most one update in flight).
    /// </summary>
    public (List<HistoryReadEntry> Entries, List<(SensorHistory Sensor, int Tier)> Targets)? BuildUpdate()
    {
        var tiers = TierArray;
        if (_sensors.IsEmpty || tiers.Length == 0)
        {
            return null;
        }

        var now = Stopwatch.GetTimestamp();
        var wall = HistorySegments.ToEpochTicks(_session.Clock.GetUtcNow());
        var entries = new List<HistoryReadEntry>();
        var targets = new List<(SensorHistory, int)>();
        var chunks = new List<HistoryReadEntry>();
        long points = 0;
        foreach (var (id, sensor) in _sensors)
        {
            if (Stopwatch.GetElapsedTime(sensor.LastUsed, now) > EvictAfter)
            {
                _sensors.TryRemove(id, out _);
                continue;
            }

            if (!sensor.Fetched && !sensor.RetryDue(now))
            {
                continue;
            }

            for (var t = 0; t < tiers.Length; t++)
            {
                chunks.Clear();
                sensor.AddEntries(tiers, t, wall, chunks);
                foreach (var chunk in chunks)
                {
                    // Over the budget: the rest follows with the next frame (each tier resumes at its newest bucket).
                    if (points + chunk.MaxPoints > IpcProtocol.MaxHistoryPointsPerRequest && entries.Count > 0)
                    {
                        return (entries, targets);
                    }

                    points += chunk.MaxPoints;
                    entries.Add(chunk);
                    targets.Add((sensor, t));
                }
            }
        }

        return entries.Count == 0 ? null : (entries, targets);
    }

    /// <summary>Applies the answer to <see cref="BuildUpdate"/> (on the thread that completes the call).</summary>
    public void ApplyUpdate(List<(SensorHistory Sensor, int Tier)> targets, HistoryReadResult[] results)
    {
        var tiers = TierArray;
        var now = HistorySegments.ToEpochTicks(_session.Clock.GetUtcNow());
        for (var i = 0; i < targets.Count && i < results.Length; i++)
        {
            var (sensor, tier) = targets[i];
            if (tier < tiers.Length)
            {
                sensor.Apply(tiers, tier, results[i], now);
            }
        }
    }

    private SensorHistory? GetOrFetch(SensorId id, HistoryTier[] tiers)
    {
        var now = Stopwatch.GetTimestamp();
        if (_sensors.TryGetValue(id, out var cached) && (cached.Fetched || !cached.RetryDue(now)))
        {
            cached.LastUsed = now;
            return cached;
        }

        if (!_session.IsConnected)
        {
            return null;
        }

        var sensor = new SensorHistory(id, tiers.Length) { LastUsed = now };
        var wall = HistorySegments.ToEpochTicks(_session.Clock.GetUtcNow());
        var entries = new List<HistoryReadEntry>();
        var tierOf = new List<int>();
        for (var t = 0; t < tiers.Length; t++)
        {
            var before = entries.Count;
            sensor.AddEntries(tiers, t, wall, entries);
            for (var i = before; i < entries.Count; i++)
            {
                tierOf.Add(t);
            }
        }

        // Usually one request; very large tiers take several, each within the protocol's limit.
        var start = 0;
        while (start < entries.Count)
        {
            var end = start;
            long points = 0;
            while (end < entries.Count && (end == start || points + entries[end].MaxPoints <= IpcProtocol.MaxHistoryPointsPerRequest))
            {
                points += entries[end++].MaxPoints;
            }

            var batch = entries.GetRange(start, end - start);
            if (!_session.TryCall(_readType, w => MessageCodec.Write(w, batch),
                    static (ref MessageReader r) => MessageCodec.ReadHistoryResults(ref r), out var results) ||
                results.Length != batch.Count)
            {
                // Not answered: remember the failure briefly instead of asking again for every column.
                sensor.MarkFailed(now);
                break;
            }

            for (var i = 0; i < results.Length; i++)
            {
                sensor.Apply(tiers, tierOf[start + i], results[i], wall);
            }

            start = end;
        }

        _sensors[id] = sensor;
        return sensor;
    }

    /// <summary>The cached tiers of one sensor.</summary>
    internal sealed class SensorHistory(SensorId id, int tierCount)
    {
        private readonly Lock _lock = new();
        private readonly TierBuckets[] _tiers = CreateTiers(tierCount);
        private long _failedAt;
        private int _fetched;

        public long LastUsed { get; set; }

        public bool Contains { get; private set; }

        public bool Fetched => Volatile.Read(ref _fetched) != 0;

        public bool RetryDue(long now) => Stopwatch.GetElapsedTime(Volatile.Read(ref _failedAt), now) >= FailureBackoff;

        public void MarkFailed(long now) => Volatile.Write(ref _failedAt, now);

        /// <summary>The request for tier <paramref name="tier"/>: from its newest cached bucket, or from its segment start.</summary>
        public HistoryReadEntry UpdateEntry(HistoryTier[] tiers, int tier, long now)
        {
            var resolution = tiers[tier].Resolution.Ticks;
            var start = HistorySegments.SegmentStart(tiers, tier, now);
            long from;
            lock (_lock)
            {
                from = _tiers[tier].NewestStart(resolution) is { } newest && newest >= start ? newest : start;
            }

            var points = (int)Math.Min(tiers[tier].Capacity + 4L, ((now - from) / resolution) + 4);
            return new HistoryReadEntry(id, HistorySegments.ToTime(from), HistorySegments.ToTime(now + resolution),
                tiers[tier].Resolution, Math.Max(4, points));
        }

        /// <summary>
        /// <see cref="UpdateEntry"/>, split into chunks of at most <see cref="ChunkPoints"/> buckets (plus slack for a
        /// tier boundary), oldest first.
        /// </summary>
        public void AddEntries(HistoryTier[] tiers, int tier, long now, List<HistoryReadEntry> entries)
        {
            var whole = UpdateEntry(tiers, tier, now);
            if (whole.MaxPoints <= ChunkPoints)
            {
                entries.Add(whole);
                return;
            }

            var resolution = tiers[tier].Resolution.Ticks;
            var first = HistorySegments.FloorDiv(HistorySegments.ToEpochTicks(whole.Oldest), resolution);
            var last = HistorySegments.FloorDiv(HistorySegments.ToEpochTicks(whole.Newest), resolution);
            for (var number = first; number <= last; number += ChunkPoints)
            {
                var end = Math.Min(last, number + ChunkPoints - 1);
                var newest = end == last ? whole.Newest : HistorySegments.ToTime(end * resolution);
                entries.Add(new HistoryReadEntry(id, HistorySegments.ToTime(number * resolution), newest,
                    tiers[tier].Resolution, (int)(end - number + 1) + 4));
            }
        }

        public void Apply(HistoryTier[] tiers, int tier, HistoryReadResult result, long now)
        {
            lock (_lock)
            {
                Contains = result.Contains;
                _tiers[tier].Merge(result.Points, tiers[tier].Resolution.Ticks, HistorySegments.SegmentStart(tiers, tier, now),
                    tiers[tier].Capacity);
            }

            Volatile.Write(ref _fetched, 1);
        }

        /// <summary><see cref="HistoryStore.Read"/>, answered from the cached tiers.</summary>
        public int Read(HistoryTier[] tiers, int first, long now, long from, long to, Span<HistoryPoint> destination)
        {
            Span<long> low = stackalloc long[tiers.Length];
            Span<long> high = stackalloc long[tiers.Length];
            HistorySegments.Compute(tiers, first, now, low, high);
            lock (_lock)
            {
                if (!Contains || _tiers.Length != tiers.Length)
                {
                    return 0;
                }

                // Oldest first: coarse segments hold the older data.
                var written = 0;
                for (var t = tiers.Length - 1; t >= first && written < destination.Length; t--)
                {
                    written += _tiers[t].ReadSegment(tiers[t].Resolution.Ticks, low[t], high[t], from, to,
                        destination[written..]);
                }

                return written;
            }
        }

        private static TierBuckets[] CreateTiers(int count)
        {
            var tiers = new TierBuckets[count];
            for (var i = 0; i < count; i++)
            {
                tiers[i] = new TierBuckets();
            }

            return tiers;
        }
    }

    /// <summary>
    /// A run of consecutive buckets of one tier, as the collector returned them (missing buckets come as explicit
    /// gaps, so bucket <c>n</c> is at index <c>n - first</c>).
    /// </summary>
    internal sealed class TierBuckets
    {
        private const int Headroom = 64;

        private HistoryPoint[] _points = [];
        private long _firstNumber;
        private int _count;

        public long? NewestStart(long resolution) => _count == 0 ? null : (_firstNumber + _count - 1) * resolution;

        /// <summary>
        /// Takes received buckets: they replace the cached ones from their first bucket on (the newest bucket grows
        /// until its time is over). Buckets before <paramref name="segmentStart"/> can no longer be read and are dropped.
        /// </summary>
        public void Merge(HistoryPoint[] points, long resolution, long segmentStart, int capacity)
        {
            // If the collector's clock crossed a tier boundary after this request was built, the answer starts with a
            // bucket of the next coarser tier: it is spaced wider than this tier's buckets. Skip it.
            var skip = 0;
            while (skip + 1 < points.Length && (points[skip + 1].Time - points[skip].Time).Ticks != resolution)
            {
                skip++;
            }

            var received = points.AsSpan(skip);
            if (received.IsEmpty)
            {
                return;
            }

            var number = HistorySegments.FloorDiv(HistorySegments.ToEpochTicks(received[0].Time), resolution);
            var keep = _count == 0 ? -1 : number - _firstNumber;
            if (keep < 0 || keep > _count)
            {
                // Nothing cached, or not adjacent: start over with what arrived.
                _firstNumber = number;
                keep = 0;
            }

            var needed = (int)keep + received.Length;
            if (needed > _points.Length)
            {
                var grown = new HistoryPoint[Math.Max(needed, capacity) + Headroom];
                _points.AsSpan(0, (int)keep).CopyTo(grown);
                _points = grown;
            }

            received.CopyTo(_points.AsSpan((int)keep));
            _count = needed;

            // Drop buckets no read can reach any more, once enough piled up to make the copy worthwhile.
            var drop = HistorySegments.CeilDiv(segmentStart, resolution) - _firstNumber;
            if (drop >= Headroom / 2 && drop < _count)
            {
                _points.AsSpan((int)drop, _count - (int)drop).CopyTo(_points);
                _count -= (int)drop;
                _firstNumber += drop;
            }
        }

        /// <summary>The store's segment read: one point per bucket number in the segment and the range, gaps included.</summary>
        public int ReadSegment(long resolution, long low, long high, long from, long to, Span<HistoryPoint> destination)
        {
            if (low >= high)
            {
                return 0;
            }

            var (firstNumber, lastNumber) = HistorySegments.BucketRange(resolution, low, high, from, to);
            var written = 0;
            for (var number = firstNumber; number <= lastNumber && written < destination.Length; number++)
            {
                var index = number - _firstNumber;
                destination[written++] = index >= 0 && index < _count
                    ? _points[index]
                    : new HistoryPoint(HistorySegments.ToTime(number * resolution), double.NaN, double.NaN, double.NaN);
            }

            return written;
        }
    }
}
