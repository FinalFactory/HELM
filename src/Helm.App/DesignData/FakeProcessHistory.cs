using Helm.Core.History;
using Helm.Core.Processes;

namespace Helm.App.DesignData;

/// <summary>
/// Per-process history computed from the synthetic signals, consistent with <see cref="SyntheticProcesses"/>: each
/// application keeps the share of the total CPU and the memory it has in the synthetic process list, and the total
/// follows <see cref="SyntheticSignals.Cpu"/> at the moment asked for. Like the real history it only knows the
/// busiest applications (<see cref="TopN"/>) and nothing outside the retained span. Thread-safe: no mutable state.
/// </summary>
public sealed class FakeProcessHistory : IProcessHistory
{
    /// <summary>Applications kept, as the real history keeps the top N per sample.</summary>
    public const int TopN = 10;

    private readonly SyntheticSignals _signals;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<HistoryTier> _tiers;
    private readonly TimeSpan _span;
    private readonly Group[] _groups;

    /// <param name="signals">The signals the rest of the fake session uses.</param>
    /// <param name="time">Clock for "now".</param>
    /// <param name="sensorTiers">The sensor history's tiers; process history uses them minus those finer than 2 s.</param>
    public FakeProcessHistory(SyntheticSignals signals, TimeProvider time, IReadOnlyList<HistoryTier> sensorTiers)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(sensorTiers);
        _signals = signals;
        _time = time;
        _tiers = ProcessHistoryOptions.TiersFor(sensorTiers);
        _span = _tiers.Count > 0 ? _tiers[^1].Span : TimeSpan.Zero;

        // The synthetic list at 100 % total CPU gives each application's share of the total.
        var snapshot = SyntheticProcesses.Create(signals.Anchor, 100, 0);
        _groups = [.. snapshot.Processes
            .GroupBy(static p => p.GroupKey, StringComparer.Ordinal)
            .Select(static g => new Group(g.Key, g.First().Name, g.Sum(static p => p.CpuPercent) / 100,
                g.Sum(static p => (double)p.PrivateBytes)))
            .OrderByDescending(static g => g.CpuShare)
            .Take(TopN)];
    }

    public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count)
    {
        if (count <= 0 || _tiers.Count == 0 || !Covers(moment))
        {
            return [];
        }

        var resolution = _tiers[0].Resolution;
        var total = TotalCpu(BucketStart(moment, resolution), resolution);
        var top = new List<ProcessHistoryEntry>(Math.Min(count, _groups.Length));
        foreach (var group in _groups)
        {
            if (top.Count == count)
            {
                break;
            }

            top.Add(new ProcessHistoryEntry(group.Key, group.Name, group.CpuShare * total, group.MemoryBytes));
        }

        return top;
    }

    public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        var group = Array.Find(_groups, g => string.Equals(g.Key, groupKey, StringComparison.Ordinal));
        if (group is null || newest < oldest || _tiers.Count == 0)
        {
            return 0;
        }

        // Coarsest tier whose resolution is at most the requested one (the finest when none is).
        var step = _tiers[0].Resolution;
        foreach (var tier in _tiers)
        {
            if (tier.Resolution <= resolution)
            {
                step = tier.Resolution;
            }
        }

        var now = _time.GetUtcNow();
        if (oldest < now - _span)
        {
            oldest = now - _span;
        }

        var written = 0;
        for (var start = BucketStart(oldest, step); start <= newest && start <= now && written < destination.Length;
             start += step)
        {
            var value = metric == ProcessMetric.Memory ? group.MemoryBytes : group.CpuShare * TotalCpu(start, step);
            destination[written++] = new HistoryPoint(start, value, value, value);
        }

        return written;
    }

    private bool Covers(DateTimeOffset moment)
    {
        var now = _time.GetUtcNow();
        return moment <= now && moment >= now - _span;
    }

    private double TotalCpu(DateTimeOffset bucketStart, TimeSpan resolution) =>
        SyntheticSignals.Cpu(_signals.AgeOf(bucketStart + resolution / 2));

    private static DateTimeOffset BucketStart(DateTimeOffset time, TimeSpan resolution) =>
        new(time.UtcTicks / resolution.Ticks * resolution.Ticks, TimeSpan.Zero);

    private sealed record Group(string Key, string Name, double CpuShare, double MemoryBytes);
}
