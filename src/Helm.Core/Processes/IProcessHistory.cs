using Helm.Core.History;

namespace Helm.Core.Processes;

/// <summary>Per-process value kept in history.</summary>
public enum ProcessMetric : byte
{
    /// <summary>CPU share of the whole machine in percent.</summary>
    Cpu,

    /// <summary>Private memory in bytes.</summary>
    Memory,
}

/// <param name="GroupKey">Application group (<see cref="ProcessInfo.GroupKey"/>).</param>
/// <param name="Name">Display name of the group.</param>
/// <param name="CpuPercent">Average CPU share around the moment, NaN when unknown.</param>
/// <param name="MemoryBytes">Average private memory around the moment, NaN when unknown.</param>
public sealed record ProcessHistoryEntry(string GroupKey, string Name, double CpuPercent, double MemoryBytes);

/// <summary>
/// History of the busiest applications (spec section 8: trace a past spike to a process). The collector records the
/// top-N application groups by CPU at each process sample (in the background only those above the threshold), so a
/// moment in the past can be answered with "these processes were busy then". Thread-safe.
/// </summary>
public interface IProcessHistory
{
    /// <summary>The busiest groups in the bucket containing <paramref name="moment"/>, by CPU, at most <paramref name="count"/>.</summary>
    IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count);

    /// <summary>One group's metric over a range; same tier rules as <see cref="IHistoryReader.Read"/>.</summary>
    int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
        Span<HistoryPoint> destination);
}

/// <summary>History that records nothing (history off, or a platform without processes).</summary>
public sealed class EmptyProcessHistory : IProcessHistory
{
    public static EmptyProcessHistory Instance { get; } = new();

    public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count) => [];

    public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination) => 0;
}
