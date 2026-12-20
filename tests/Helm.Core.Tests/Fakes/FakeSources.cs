using Helm.Core.Platform;

namespace Helm.Core.Tests.Fakes;

internal sealed class FakeCpuSource : ICpuSource
{
    public FakeCpuSource(int logicalProcessors, CpuTimeFields fields = AllFields, IReadOnlyList<int>? packages = null)
    {
        Info = new CpuInfo("Test CPU", "TestVendor", logicalProcessors, logicalProcessors / 2, packages);
        SupportedFields = fields;
        Times = new CpuTimes[logicalProcessors];
    }

    public const CpuTimeFields AllFields = CpuTimeFields.User | CpuTimeFields.Nice | CpuTimeFields.System |
        CpuTimeFields.Idle | CpuTimeFields.IoWait | CpuTimeFields.Irq | CpuTimeFields.SoftIrq | CpuTimeFields.Steal;

    public CpuInfo Info { get; set; }

    public CpuTimeFields SupportedFields { get; set; }

    /// <summary>The cumulative times returned by the next read; tests mutate them in place.</summary>
    public CpuTimes[] Times { get; }

    public bool Fail { get; set; }

    public int ReadCount { get; private set; }

    public bool TryReadTimes(Span<CpuTimes> perProcessor)
    {
        ReadCount++;
        if (Fail)
        {
            return false;
        }

        Times.AsSpan().CopyTo(perProcessor);
        return true;
    }
}

internal sealed class FakeCpuFrequencySource(int logicalProcessors) : ICpuFrequencySource
{
    public double[] Hertz { get; } = new double[logicalProcessors];

    public bool Fail { get; set; }

    public bool TryReadFrequencies(Span<double> hertzPerProcessor)
    {
        if (Fail)
        {
            return false;
        }

        Hertz.AsSpan().CopyTo(hertzPerProcessor);
        return true;
    }
}

internal sealed class FakeMemorySource(MemoryFields fields) : IMemorySource
{
    public MemoryFields SupportedFields { get; set; } = fields;

    public MemoryReading Reading { get; set; }

    public bool Fail { get; set; }

    public bool TryRead(out MemoryReading reading)
    {
        reading = Reading;
        return !Fail;
    }
}

internal sealed class FakeDiskSource : IDiskSource
{
    public FakeDiskSource(DiskCounterFields fields, params DiskInfo[] disks)
    {
        SupportedFields = fields;
        Disks = disks;
        Counters = new DiskCounters[disks.Length];
    }

    public IReadOnlyList<DiskInfo> Disks { get; private set; }

    public DiskCounterFields SupportedFields { get; set; }

    public DiskCounters[] Counters { get; private set; }

    /// <summary>
    /// When set, the next read switches to this list and reports <see cref="DeviceReadStatus.Changed"/>.
    /// </summary>
    public DiskInfo[]? PendingDisks { get; set; }

    public bool Fail { get; set; }

    /// <summary>Reads that returned <see cref="DeviceReadStatus.Ok"/> or <see cref="DeviceReadStatus.Changed"/>.</summary>
    public int ReadCount { get; private set; }

    public DeviceReadStatus Read(Span<DiskCounters> counters)
    {
        if (Fail)
        {
            return DeviceReadStatus.Failed;
        }

        if (PendingDisks is { } pending)
        {
            // Like the OS: devices that stay keep their cumulative counters, new ones start at zero.
            Counters = CarryOver(Disks, Counters, pending, static d => d.Key);
            Disks = pending;
            PendingDisks = null;
            ReadCount++;
            return DeviceReadStatus.Changed;
        }

        ReadCount++;
        Counters.AsSpan().CopyTo(counters);
        return DeviceReadStatus.Ok;
    }

    /// <summary>Builds the counter array for <paramref name="next"/>, keeping the counters of keys that stayed.</summary>
    internal static TCounters[] CarryOver<TInfo, TCounters>(IReadOnlyList<TInfo> previous, TCounters[] counters,
        TInfo[] next, Func<TInfo, string> key)
        where TCounters : struct
    {
        var result = new TCounters[next.Length];
        for (var i = 0; i < next.Length; i++)
        {
            for (var j = 0; j < previous.Count; j++)
            {
                if (key(previous[j]) == key(next[i]))
                {
                    result[i] = counters[j];
                    break;
                }
            }
        }

        return result;
    }
}

internal sealed class FakeNetworkSource : INetworkSource
{
    public FakeNetworkSource(NetworkCounterFields fields, params NetworkInterfaceInfo[] interfaces)
    {
        SupportedFields = fields;
        Interfaces = interfaces;
        Counters = new NetworkCounters[interfaces.Length];
    }

    public IReadOnlyList<NetworkInterfaceInfo> Interfaces { get; private set; }

    public NetworkCounterFields SupportedFields { get; set; }

    public NetworkCounters[] Counters { get; private set; }

    /// <summary>
    /// When set, the next read switches to this list and reports <see cref="DeviceReadStatus.Changed"/>.
    /// </summary>
    public NetworkInterfaceInfo[]? PendingInterfaces { get; set; }

    public bool Fail { get; set; }

    /// <summary>Reads that returned <see cref="DeviceReadStatus.Ok"/> or <see cref="DeviceReadStatus.Changed"/>.</summary>
    public int ReadCount { get; private set; }

    public DeviceReadStatus Read(Span<NetworkCounters> counters)
    {
        if (Fail)
        {
            return DeviceReadStatus.Failed;
        }

        if (PendingInterfaces is { } pending)
        {
            Counters = FakeDiskSource.CarryOver(Interfaces, Counters, pending, static i => i.Key);
            Interfaces = pending;
            PendingInterfaces = null;
            ReadCount++;
            return DeviceReadStatus.Changed;
        }

        ReadCount++;
        Counters.AsSpan().CopyTo(counters);
        return DeviceReadStatus.Ok;
    }
}
