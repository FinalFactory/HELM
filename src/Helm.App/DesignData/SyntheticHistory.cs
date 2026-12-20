using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.DesignData;

/// <summary>
/// A history computed from the synthetic signals instead of stored: a full 24 h of tiered buckets for the demo and
/// for UI tests, without waiting a day. Follows the <see cref="IHistoryReader"/> contract (tier choice, fallback to
/// coarser tiers for older data, oldest first, no allocation). Thread-safe: it has no mutable state.
/// </summary>
public sealed class SyntheticHistory : IHistoryReader
{
    private readonly SyntheticSignals _signals;
    private readonly TimeProvider _time;
    private readonly Dictionary<SensorId, Func<double, double>> _sensors;

    public SyntheticHistory(SyntheticSignals signals, TimeProvider time, IEnumerable<SyntheticSensor> sensors,
        IReadOnlyList<HistoryTier>? tiers = null)
        : this(signals, time, (sensors ?? throw new ArgumentNullException(nameof(sensors)))
            .Select(static s => (s.Id, s.Signal)), tiers)
    {
    }

    /// <summary>A history of plain signals by id (series that are not sensors, such as per-app network traffic).</summary>
    public SyntheticHistory(SyntheticSignals signals, TimeProvider time,
        IEnumerable<(SensorId Id, Func<double, double> Signal)> series, IReadOnlyList<HistoryTier>? tiers = null)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(series);
        _signals = signals;
        _time = time;
        _sensors = series.ToDictionary(static s => s.Id, static s => s.Signal);
        Tiers = tiers ??
        [
            new HistoryTier(TimeSpan.FromSeconds(1), 600),
            new HistoryTier(TimeSpan.FromSeconds(10), 720),
            new HistoryTier(TimeSpan.FromMinutes(2), 720),
        ];
    }

    public IReadOnlyList<HistoryTier> Tiers { get; }

    public bool Contains(SensorId sensor) => _sensors.ContainsKey(sensor);

    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor)
    {
        if (!Contains(sensor))
        {
            return null;
        }

        var now = _time.GetUtcNow();
        return (now - Tiers[^1].Span, now);
    }

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination)
    {
        if (!_sensors.TryGetValue(sensor, out var signal) || newest < oldest || Tiers.Count == 0)
        {
            return 0;
        }

        var now = _time.GetUtcNow();
        if (newest > now)
        {
            newest = now;
        }

        // Coarsest tier whose resolution is at most the requested one (the finest when none is).
        var first = 0;
        for (var i = 0; i < Tiers.Count; i++)
        {
            if (Tiers[i].Resolution <= resolution)
            {
                first = i;
            }
        }

        var written = 0;
        var cursor = oldest;
        while (cursor <= newest && written < destination.Length)
        {
            // Data older than a tier's reach comes from the next coarser tier.
            var tierIndex = first;
            while (tierIndex < Tiers.Count - 1 && cursor < now - Tiers[tierIndex].Span)
            {
                tierIndex++;
            }

            var tier = Tiers[tierIndex];
            if (cursor < now - tier.Span)
            {
                cursor = now - tier.Span;
                continue;
            }

            var step = tier.Resolution.Ticks;
            var start = new DateTimeOffset(cursor.UtcTicks / step * step, TimeSpan.Zero);
            destination[written++] = Aggregate(signal, start, tier.Resolution);
            cursor = start + tier.Resolution;
        }

        return written;
    }

    private HistoryPoint Aggregate(Func<double, double> signal, DateTimeOffset start, TimeSpan resolution)
    {
        // A 1 s bucket holds one sample in a real store, so min = average = max; coarser buckets sample the signal.
        var samples = resolution <= TimeSpan.FromSeconds(1) ? 1 : 6;
        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
        for (var k = 0; k < samples; k++)
        {
            var time = start + resolution * ((k + 0.5) / samples);
            var value = signal(_signals.AgeOf(time));
            min = Math.Min(min, value);
            max = Math.Max(max, value);
            sum += value;
        }

        return new HistoryPoint(start, min, sum / samples, max);
    }
}
