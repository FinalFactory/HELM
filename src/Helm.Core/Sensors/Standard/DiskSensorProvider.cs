using Helm.Core.Platform;

namespace Helm.Core.Sensors.Standard;

/// <summary>Per-disk and total throughput, IOPS and active time from any <see cref="IDiskSource"/>.</summary>
public sealed class DiskSensorProvider : ISensorProvider
{
    private readonly IDiskSource _source;
    private DiskCounters[] _counters = [];
    private DiskState[] _disks = [];
    private SensorHandle _totalRead;
    private SensorHandle _totalWrite;

    public DiskSensorProvider(IDiskSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
    }

    public string Name => "disk";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public void Discover(ISensorRegistrar registrar)
    {
        var disks = _source.Disks;
        var fields = _source.SupportedFields;

        // Rate state survives rediscovery for disks that stayed, so a hotplug elsewhere costs them nothing.
        var previous = new Dictionary<string, DiskState>(StringComparer.Ordinal);
        foreach (var state in _disks)
        {
            previous.TryAdd(state.Key, state);
        }

        _counters = new DiskCounters[disks.Count];
        _disks = new DiskState[disks.Count];

        registrar.AddComponent(new ComponentInfo(ComponentIds.Storage, ComponentKind.Storage, "Storage",
            ComponentIds.System));
        var hasBytes = (fields & DiskCounterFields.Bytes) != 0;
        _totalRead = hasBytes
            ? registrar.AddSensor(new SensorInfo(ComponentIds.Storage, "read", "Read", SensorKind.DataRate,
                SensorRole.DiskTotalReadRate))
            : default;
        _totalWrite = hasBytes
            ? registrar.AddSensor(new SensorInfo(ComponentIds.Storage, "write", "Write", SensorKind.DataRate,
                SensorRole.DiskTotalWriteRate))
            : default;

        var ids = new ComponentIdSet();
        for (var i = 0; i < disks.Count; i++)
        {
            var disk = disks[i];
            var id = ids.Claim(ComponentIds.Disk(disk.Key));
            var properties = new Dictionary<string, string> { [ComponentProperties.Key] = disk.Key };
            if (disk.Model is not null)
            {
                properties[ComponentProperties.Model] = disk.Model;
            }

            if (disk.CapacityBytes is { } capacity)
            {
                properties[ComponentProperties.CapacityBytes] = ComponentProperties.FormatInteger(capacity);
            }

            registrar.AddComponent(new ComponentInfo(id, ComponentKind.Disk, disk.Name, ComponentIds.Storage, properties));

            ref var state = ref _disks[i];
            if (previous.Remove(disk.Key, out var kept))
            {
                state = kept;
            }

            state.Key = disk.Key;
            state.CountsTowardTotal = disk.CountsTowardTotal;
            state.Read = state.Write = state.ReadOps = state.WriteOps = state.Active = default;
            if (hasBytes)
            {
                state.Read = registrar.AddSensor(new SensorInfo(id, "read", "Read", SensorKind.DataRate,
                    SensorRole.DiskReadRate));
                state.Write = registrar.AddSensor(new SensorInfo(id, "write", "Write", SensorKind.DataRate,
                    SensorRole.DiskWriteRate));
            }

            if ((fields & DiskCounterFields.Operations) != 0)
            {
                state.ReadOps = registrar.AddSensor(new SensorInfo(id, "read-ops", "Read operations", SensorKind.Rate));
                state.WriteOps = registrar.AddSensor(new SensorInfo(id, "write-ops", "Write operations",
                    SensorKind.Rate));
            }

            if ((fields & DiskCounterFields.BusyTime) != 0)
            {
                state.Active = registrar.AddSensor(new SensorInfo(id, "active", "Active time", SensorKind.Utilization,
                    SensorRole.DiskActiveTime));
            }
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        switch (_source.Read(_counters))
        {
            case DeviceReadStatus.Failed:
                return SampleStatus.Failed;
            case DeviceReadStatus.Changed:
                // Nothing was read and no rate state advanced: the engine rediscovers and samples again this tick.
                return SampleStatus.TopologyChanged;
        }

        var totals = new RateTotals();
        for (var i = 0; i < _disks.Length; i++)
        {
            ref var disk = ref _disks[i];
            ref readonly var counters = ref _counters[i];

            var read = disk.ReadRate.Update(counters.ReadBytes, context);
            var write = disk.WriteRate.Update(counters.WriteBytes, context);
            var readOps = disk.ReadOpsRate.Update(counters.ReadOperations, context);
            var writeOps = disk.WriteOpsRate.Update(counters.WriteOperations, context);
            // Busy ticks per second of wall time, as a share of one second.
            var busy = disk.BusyRate.Update(counters.BusyTicks, context) / TimeSpan.TicksPerSecond * 100.0;

            SetIfValid(writer, disk.Read, read);
            SetIfValid(writer, disk.Write, write);
            SetIfValid(writer, disk.ReadOps, readOps);
            SetIfValid(writer, disk.WriteOps, writeOps);
            SetIfValid(writer, disk.Active, double.IsFinite(busy) ? Math.Clamp(busy, 0, 100) : double.NaN);

            if (disk.CountsTowardTotal)
            {
                totals.Add(read, write);
            }
        }

        totals.Write(writer, _totalRead, _totalWrite);
        return SampleStatus.Ok;
    }

    public void Dispose()
    {
        // The source is owned by PlatformServices.
    }

    private static void SetIfValid(SensorWriter writer, SensorHandle handle, double value)
    {
        if (handle.IsValid)
        {
            writer.Set(handle, value);
        }
    }

    private struct DiskState
    {
        public string Key;
        public bool CountsTowardTotal;
        public SensorHandle Read, Write, ReadOps, WriteOps, Active;
        public CounterRate ReadRate, WriteRate, ReadOpsRate, WriteOpsRate, BusyRate;
    }
}

/// <summary>Sums per-device in/out rates into a system total; unavailable when no device had a rate.</summary>
internal struct RateTotals
{
    private double _in;
    private double _out;
    private bool _hasIn;
    private bool _hasOut;

    public void Add(double inRate, double outRate)
    {
        if (double.IsFinite(inRate))
        {
            _in += inRate;
            _hasIn = true;
        }

        if (double.IsFinite(outRate))
        {
            _out += outRate;
            _hasOut = true;
        }
    }

    public readonly void Write(SensorWriter writer, SensorHandle inHandle, SensorHandle outHandle)
    {
        if (inHandle.IsValid && _hasIn)
        {
            writer.Set(inHandle, _in);
        }

        if (outHandle.IsValid && _hasOut)
        {
            writer.Set(outHandle, _out);
        }
    }
}
