using Helm.Core.Sensors;

namespace Helm.Core.History;

/// <summary>
/// One aggregated bucket of sensor history. Every bucket keeps minimum, average and maximum, so a short spike stays
/// visible after older data was compressed into coarse buckets (the graph draws min–max as a band behind the average).
/// All three are NaN for a bucket without samples (a gap: HELM was not running or the sensor was unavailable).
/// </summary>
/// <param name="Time">Start of the bucket (UTC).</param>
/// <param name="Min">Smallest sample in the bucket.</param>
/// <param name="Average">Mean of the samples in the bucket.</param>
/// <param name="Max">Largest sample in the bucket.</param>
public readonly record struct HistoryPoint(DateTimeOffset Time, double Min, double Average, double Max)
{
    public bool IsGap => double.IsNaN(Average);
}

/// <summary>One resolution level of the history: <see cref="Capacity"/> buckets of <see cref="Resolution"/> each.</summary>
public sealed record HistoryTier(TimeSpan Resolution, int Capacity)
{
    /// <summary>How far back this tier reaches.</summary>
    public TimeSpan Span => Resolution * Capacity;
}

/// <summary>
/// Read access to the tiered sensor history (spec section 5). Thread-safe: the UI reads while the sampling thread
/// writes. Sensors are addressed by <see cref="SensorId"/>, so history survives restarts and topology changes.
/// </summary>
public interface IHistoryReader
{
    /// <summary>Tiers from finest to coarsest, for example 1 s × 600, 10 s × 720, 2 min × 720.</summary>
    IReadOnlyList<HistoryTier> Tiers { get; }

    /// <summary>
    /// Writes the buckets that overlap <c>[oldest, newest]</c> into <paramref name="destination"/>, oldest first, using the
    /// coarsest tier whose resolution is at most <paramref name="resolution"/> and that still covers
    /// <paramref name="oldest"/> (falling back to coarser tiers for older data, so one call can mix tiers: fine buckets
    /// for recent data, coarse ones further back). Allocates nothing.
    /// </summary>
    /// <returns>The number of points written; fewer than requested when the destination is full.</returns>
    int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination);

    /// <summary>Oldest and newest bucket with data for the sensor, or null when there is none.</summary>
    (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor);

    /// <summary>Whether history is kept for the sensor at all.</summary>
    bool Contains(SensorId sensor);
}
