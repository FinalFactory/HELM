namespace Helm.Core.History;

/// <summary>
/// The tier rules of <see cref="HistoryStore.Read"/>: bucket numbering since the epoch, the tier a read starts at, and
/// which time range each tier answers for at a given moment. The one copy of these rules: the store reads with them,
/// and the collector client's cache (<c>Helm.Ipc</c> <c>RemoteHistory</c>) assembles reads with them, so both return
/// exactly the same points.
/// </summary>
/// <remarks>All times are ticks since <see cref="EpochTicks"/> (2020-01-01 UTC). Allocation-free.</remarks>
public static class HistorySegments
{
    /// <summary>
    /// Bucket numbers count whole resolutions from 2020-01-01 UTC, so they fit 32 bits: at 1 s resolution until the
    /// year 2156. Part of the history file format.
    /// </summary>
    public static readonly long EpochTicks = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>The coarsest tier whose resolution is at most <paramref name="resolution"/>; the finest when none is.</summary>
    public static int FirstTier(IReadOnlyList<HistoryTier> tiers, TimeSpan resolution)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        var first = 0;
        for (var t = 0; t < tiers.Count; t++)
        {
            if (tiers[t].Resolution <= resolution)
            {
                first = t;
            }
        }

        return first;
    }

    /// <summary>Same as <see cref="FirstTier(IReadOnlyList{HistoryTier}, TimeSpan)"/> over resolutions in ticks.</summary>
    public static int FirstTier(ReadOnlySpan<long> resolutionTicks, TimeSpan resolution)
    {
        var first = 0;
        for (var t = 0; t < resolutionTicks.Length; t++)
        {
            if (resolutionTicks[t] <= resolution.Ticks)
            {
                first = t;
            }
        }

        return first;
    }

    /// <summary>
    /// One segment <c>[low, high)</c> per tier from <paramref name="first"/> to the coarsest, in ticks since the epoch,
    /// newest (tier <paramref name="first"/>) to oldest. Each tier covers the buckets still in its ring; older time
    /// falls to the next coarser tier, and a boundary is rounded up to the coarser resolution so two tiers never
    /// cover the same time twice. Entries before <paramref name="first"/> are left untouched.
    /// </summary>
    public static void Compute(IReadOnlyList<HistoryTier> tiers, int first, long now, Span<long> low, Span<long> high)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        Span<long> resolutions = stackalloc long[tiers.Count];
        Span<int> capacities = stackalloc int[tiers.Count];
        for (var t = 0; t < tiers.Count; t++)
        {
            resolutions[t] = tiers[t].Resolution.Ticks;
            capacities[t] = tiers[t].Capacity;
        }

        Compute(resolutions, capacities, first, now, low, high);
    }

    /// <summary>Same as <see cref="Compute(IReadOnlyList{HistoryTier}, int, long, Span{long}, Span{long})"/> over raw tier arrays.</summary>
    public static void Compute(ReadOnlySpan<long> resolutionTicks, ReadOnlySpan<int> capacities, int first, long now,
        Span<long> low, Span<long> high)
    {
        var limit = (FloorDiv(now, resolutionTicks[first]) + 1) * resolutionTicks[first];
        for (var t = first; t < resolutionTicks.Length; t++)
        {
            var resolution = resolutionTicks[t];
            var current = FloorDiv(now, resolution);
            var windowLow = Math.Max(0, (current - capacities[t] + 1) * resolution);
            var windowHigh = (current + 1) * resolution;
            high[t] = Math.Min(limit, windowHigh);
            low[t] = windowLow;
            if (t + 1 < resolutionTicks.Length)
            {
                var coarser = resolutionTicks[t + 1];
                low[t] = Math.Min(high[t], CeilDiv(windowLow, coarser) * coarser);
            }

            limit = Math.Min(limit, low[t]);
        }
    }

    /// <summary>
    /// Where tier <paramref name="tier"/>'s own segment starts when reads start at it: the oldest bucket of that tier
    /// any read uses.
    /// </summary>
    public static long SegmentStart(IReadOnlyList<HistoryTier> tiers, int tier, long now)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        Span<long> low = stackalloc long[tiers.Count];
        Span<long> high = stackalloc long[tiers.Count];
        Compute(tiers, tier, now, low, high);
        return low[tier];
    }

    /// <summary>
    /// The bucket numbers a segment <c>[low, high)</c> contributes to a read of <c>[from, to]</c>; empty when
    /// <paramref name="first"/> &gt; <paramref name="last"/>. Bucket numbers are 32-bit in the file, so the range ends
    /// at <see cref="uint.MaxValue"/>.
    /// </summary>
    public static (long First, long Last) BucketRange(long resolution, long low, long high, long from, long to)
    {
        var first = Math.Max(0, Math.Max(CeilDiv(low, resolution), FloorDiv(from, resolution)));
        var last = Math.Min(Math.Min(CeilDiv(high, resolution) - 1, FloorDiv(to, resolution)), uint.MaxValue);
        return (first, last);
    }

    public static long ToEpochTicks(DateTimeOffset time) => time.UtcTicks - EpochTicks;

    public static DateTimeOffset ToTime(long epochTicks) => new(EpochTicks + epochTicks, TimeSpan.Zero);

    /// <summary>Division rounding towards negative infinity.</summary>
    public static long FloorDiv(long value, long divisor) => value >= 0 ? value / divisor : ((value + 1) / divisor) - 1;

    /// <summary>Division rounding towards positive infinity.</summary>
    public static long CeilDiv(long value, long divisor) => -FloorDiv(-value, divisor);
}
