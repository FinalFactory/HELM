using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.Runtime;

/// <summary>History when it is switched off: no tiers, no data.</summary>
internal sealed class EmptyHistoryReader : IHistoryReader
{
    public static EmptyHistoryReader Instance { get; } = new();

    public IReadOnlyList<HistoryTier> Tiers { get; } = [];

    public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination) => 0;

    public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor) => null;

    public bool Contains(SensorId sensor) => false;
}
