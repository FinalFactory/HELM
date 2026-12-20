namespace Helm.Core.Platform;

/// <summary>
/// Raw CPU time accounting. The platform only reads counters; the core turns them into utilization
/// (<see cref="Sensors.Standard.CpuSensorProvider"/>), so the math and the sensor ids are the same on every OS.
/// </summary>
/// <remarks>Read methods are called only from the sampling thread. <see cref="Info"/> must be immutable.</remarks>
public interface ICpuSource
{
    CpuInfo Info { get; }

    /// <summary>Which <see cref="CpuTimes"/> fields this platform fills. Unsupported fields stay zero.</summary>
    CpuTimeFields SupportedFields { get; }

    /// <summary>
    /// Writes cumulative times for each logical processor, in OS numbering. <paramref name="perProcessor"/> has
    /// <see cref="CpuInfo.LogicalProcessorCount"/> entries. An offline processor is written as all zeros.
    /// </summary>
    /// <returns>False when nothing could be read.</returns>
    bool TryReadTimes(Span<CpuTimes> perProcessor);
}

/// <summary>Optional: current clock per logical processor. Missing on platforms without a public API.</summary>
public interface ICpuFrequencySource
{
    /// <summary>
    /// Writes the current clock in hertz for each logical processor; NaN where unknown.
    /// <paramref name="hertzPerProcessor"/> has <see cref="CpuInfo.LogicalProcessorCount"/> entries.
    /// </summary>
    bool TryReadFrequencies(Span<double> hertzPerProcessor);
}

/// <summary>Static CPU facts.</summary>
/// <param name="ModelName">Marketing name, for example "AMD Ryzen 9 9950X3D 16-Core Processor".</param>
/// <param name="Vendor">Vendor string, or empty when unknown.</param>
/// <param name="LogicalProcessorCount">Number of logical processors the OS schedules on.</param>
/// <param name="PhysicalCoreCount">Physical cores, or 0 when unknown.</param>
/// <param name="PackageOfProcessor">
/// Package (socket) index per logical processor, or null when every processor is in package 0.
/// </param>
public sealed record CpuInfo(
    string ModelName,
    string Vendor,
    int LogicalProcessorCount,
    int PhysicalCoreCount,
    IReadOnlyList<int>? PackageOfProcessor = null)
{
    public int PackageCount => PackageOfProcessor is { Count: > 0 } map ? map.Max() + 1 : 1;

    public int GetPackage(int logicalProcessor) =>
        PackageOfProcessor is { } map && logicalProcessor < map.Count ? map[logicalProcessor] : 0;
}

/// <summary>
/// Cumulative CPU time of one logical processor in any consistent unit (jiffies, 100 ns, ticks);
/// only ratios of deltas are used. Fields follow Linux <c>/proc/stat</c>; other platforms map onto them.
/// Every field must be disjoint: <see cref="Total"/> is their sum.
/// </summary>
public struct CpuTimes
{
    public ulong User;
    public ulong Nice;

    /// <summary>Kernel time excluding idle, interrupts and deferred interrupts.</summary>
    public ulong System;
    public ulong Idle;
    public ulong IoWait;

    /// <summary>Hardware interrupt time (Windows: interrupt time).</summary>
    public ulong Irq;

    /// <summary>Deferred interrupt time (Linux: softirq, Windows: DPC).</summary>
    public ulong SoftIrq;

    /// <summary>Time stolen by the hypervisor.</summary>
    public ulong Steal;

    public readonly ulong Total => User + Nice + System + Idle + IoWait + Irq + SoftIrq + Steal;

    /// <summary>Time the processor was not available for work. I/O wait counts as idle, as on Linux.</summary>
    public readonly ulong IdleTotal => Idle + IoWait;
}

[Flags]
public enum CpuTimeFields
{
    None = 0,
    User = 1 << 0,
    Nice = 1 << 1,
    System = 1 << 2,
    Idle = 1 << 3,
    IoWait = 1 << 4,
    Irq = 1 << 5,
    SoftIrq = 1 << 6,
    Steal = 1 << 7,
}
