using Helm.Core.Platform;

namespace Helm.Core.Sensors.Standard;

/// <summary>System memory, swap and commit from any <see cref="IMemorySource"/>.</summary>
public sealed class MemorySensorProvider : ISensorProvider
{
    private readonly IMemorySource _source;
    private readonly List<(SensorHandle Handle, Func<MemoryReading, double> Select)> _direct = [];
    private SensorHandle _used;
    private SensorHandle _utilization;
    private MemoryFields _fields;

    public MemorySensorProvider(IMemorySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
    }

    public string Name => "memory";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public void Discover(ISensorRegistrar registrar)
    {
        _fields = _source.SupportedFields;
        _direct.Clear();
        _used = default;
        _utilization = default;

        registrar.AddComponent(new ComponentInfo(ComponentIds.Memory, ComponentKind.Memory, "Memory",
            ComponentIds.System));

        AddDirect(registrar, MemoryFields.Total, "total", "Total", SensorRole.MemoryTotal, static r => r.Total);
        if (CanDeriveUsed(_fields))
        {
            _used = registrar.AddSensor(new SensorInfo(ComponentIds.Memory, "used", "Used", SensorKind.Data,
                SensorRole.MemoryUsed));
            if (Has(_fields, MemoryFields.Total))
            {
                _utilization = registrar.AddSensor(new SensorInfo(ComponentIds.Memory, "utilization", "Load",
                    SensorKind.Utilization, SensorRole.MemoryUtilization));
            }
        }

        AddDirect(registrar, MemoryFields.Available, "available", "Available", SensorRole.MemoryAvailable,
            static r => r.Available);
        AddDirect(registrar, MemoryFields.Cached, "cached", "Cached", SensorRole.None, static r => r.Cached);
        AddDirect(registrar, MemoryFields.SwapTotal, "swap/total", "Swap total", SensorRole.SwapTotal,
            static r => r.SwapTotal);
        AddDirect(registrar, MemoryFields.SwapUsed, "swap/used", "Swap used", SensorRole.SwapUsed,
            static r => r.SwapUsed);
        AddDirect(registrar, MemoryFields.CommitTotal, "commit/total", "Committed", SensorRole.CommitTotal,
            static r => r.CommitTotal);
        AddDirect(registrar, MemoryFields.CommitLimit, "commit/limit", "Commit limit", SensorRole.CommitLimit,
            static r => r.CommitLimit);
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (!_source.TryRead(out var reading))
        {
            return SampleStatus.Failed;
        }

        foreach (var (handle, select) in _direct)
        {
            writer.Set(handle, select(reading));
        }

        if (_used.IsValid)
        {
            var used = UsedBytes(_fields, reading);
            writer.Set(_used, used);
            if (_utilization.IsValid && reading.Total > 0)
            {
                writer.Set(_utilization, Math.Clamp(100.0 * used / reading.Total, 0, 100));
            }
        }

        return SampleStatus.Ok;
    }

    public void Dispose()
    {
        // The source is owned by PlatformServices.
    }

    /// <summary>The platform's own "used" figure, else total minus available.</summary>
    public static double UsedBytes(MemoryFields fields, in MemoryReading reading)
    {
        if (Has(fields, MemoryFields.Used))
        {
            return reading.Used;
        }

        return reading.Available <= reading.Total ? reading.Total - reading.Available : double.NaN;
    }

    private static bool CanDeriveUsed(MemoryFields fields) =>
        Has(fields, MemoryFields.Used) || (Has(fields, MemoryFields.Total) && Has(fields, MemoryFields.Available));

    private static bool Has(MemoryFields fields, MemoryFields field) => (fields & field) == field;

    private void AddDirect(ISensorRegistrar registrar, MemoryFields field, string key, string name, SensorRole role,
        Func<MemoryReading, double> select)
    {
        if (Has(_fields, field))
        {
            _direct.Add((registrar.AddSensor(new SensorInfo(ComponentIds.Memory, key, name, SensorKind.Data, role)),
                select));
        }
    }
}
