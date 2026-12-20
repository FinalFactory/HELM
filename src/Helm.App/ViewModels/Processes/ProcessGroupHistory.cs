using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Processes;

/// <summary>
/// One application group's per-process history (<see cref="IProcessHistory"/>) seen as an <see cref="IHistoryReader"/>
/// with two pseudo sensors, so the shared <see cref="Graphs.TimeGraph"/> draws it like any sensor. Thread-safe and
/// allocation-free like the reader it wraps.
/// </summary>
public sealed class ProcessGroupHistory : IHistoryReader
{
    /// <summary>CPU share of the machine in percent.</summary>
    public static SensorId CpuSensor { get; } = new("process-group/cpu");

    /// <summary>Private memory in bytes.</summary>
    public static SensorId MemorySensor { get; } = new("process-group/memory");

    private readonly IProcessHistory _history;

    public ProcessGroupHistory(IProcessHistory history, string groupKey, IReadOnlyList<HistoryTier> tiers)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(groupKey);
        ArgumentNullException.ThrowIfNull(tiers);
        _history = history;
        GroupKey = groupKey;
        Tiers = tiers;
    }

    public string GroupKey { get; }

    public IReadOnlyList<HistoryTier> Tiers { get; }

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination) =>
        TryMetric(sensor, out var metric)
            ? _history.Read(GroupKey, metric, oldest, newest, resolution, destination)
            : 0;

    /// <summary>Not tracked: the per-process history has no range query; graphs do not need it.</summary>
    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor) => null;

    public bool Contains(SensorId sensor) => TryMetric(sensor, out _);

    /// <summary>
    /// Whether any bucket within <paramref name="span"/> before <paramref name="now"/> has data. Uses
    /// <paramref name="buffer"/> as scratch space, so it allocates nothing.
    /// </summary>
    public bool HasData(DateTimeOffset now, TimeSpan span, Span<HistoryPoint> buffer)
    {
        var resolution = Tiers.Count > 0 ? Tiers[^1].Resolution : TimeSpan.FromMinutes(2);
        var count = _history.Read(GroupKey, ProcessMetric.Cpu, now - span, now, resolution, buffer);
        for (var i = 0; i < count; i++)
        {
            if (!buffer[i].IsGap)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMetric(SensorId sensor, out ProcessMetric metric)
    {
        if (sensor == CpuSensor)
        {
            metric = ProcessMetric.Cpu;
            return true;
        }

        metric = ProcessMetric.Memory;
        return sensor == MemorySensor;
    }
}
