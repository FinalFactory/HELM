using Helm.Core.Platform;

namespace Helm.Core.Sensors.Standard;

/// <summary>
/// CPU utilization (total, per logical processor, and by time category) and clocks, from any
/// <see cref="ICpuSource"/>. All platforms share this math and these sensor ids.
/// </summary>
public sealed class CpuSensorProvider : ISensorProvider
{
    private readonly ICpuSource _source;
    private readonly ICpuFrequencySource? _frequency;
    private readonly CpuTimes[] _current;
    private readonly CpuTimes[] _previous;
    private readonly double[] _hertz;
    private readonly List<Breakdown> _breakdown = [];
    private SensorHandle[] _coreUtilization = [];
    private SensorHandle[] _coreClock = [];
    private SensorHandle _totalUtilization;
    private SensorHandle _averageClock;

    public CpuSensorProvider(ICpuSource source, ICpuFrequencySource? frequency = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _frequency = frequency;
        var count = source.Info.LogicalProcessorCount;
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1, nameof(source));
        _current = new CpuTimes[count];
        _previous = new CpuTimes[count];
        _hertz = new double[count];
    }

    public string Name => "cpu";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public void Discover(ISensorRegistrar registrar)
    {
        var info = _source.Info;
        var count = info.LogicalProcessorCount;
        var cpuName = string.IsNullOrWhiteSpace(info.ModelName) ? "CPU" : info.ModelName;

        var properties = new Dictionary<string, string>
        {
            [ComponentProperties.Model] = info.ModelName,
            [ComponentProperties.LogicalProcessors] = count.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrEmpty(info.Vendor))
        {
            properties[ComponentProperties.Vendor] = info.Vendor;
        }

        if (info.PhysicalCoreCount > 0)
        {
            properties[ComponentProperties.PhysicalCores] = info.PhysicalCoreCount.ToString(CultureInfo.InvariantCulture);
        }

        registrar.AddComponent(new ComponentInfo(ComponentIds.Cpu, ComponentKind.Cpu, cpuName, ComponentIds.System,
            properties));
        for (var package = 0; package < info.PackageCount; package++)
        {
            registrar.AddComponent(new ComponentInfo(ComponentIds.CpuPackage(package), ComponentKind.CpuPackage,
                info.PackageCount == 1 ? cpuName : $"{cpuName} #{package}", ComponentIds.Cpu));
        }

        _totalUtilization = registrar.AddSensor(new SensorInfo(ComponentIds.Cpu, "utilization", "Total",
            SensorKind.Utilization, SensorRole.CpuTotalUtilization));

        _breakdown.Clear();
        var fields = _source.SupportedFields;
        AddBreakdown(registrar, fields, CpuTimeFields.User | CpuTimeFields.Nice, "user", "User",
            static t => t.User + t.Nice);
        AddBreakdown(registrar, fields, CpuTimeFields.System, "system", "System", static t => t.System);
        AddBreakdown(registrar, fields, CpuTimeFields.IoWait, "iowait", "I/O wait", static t => t.IoWait);
        AddBreakdown(registrar, fields, CpuTimeFields.Irq, "irq", "Interrupts", static t => t.Irq);
        AddBreakdown(registrar, fields, CpuTimeFields.SoftIrq, "softirq", "Deferred interrupts", static t => t.SoftIrq);
        AddBreakdown(registrar, fields, CpuTimeFields.Steal, "steal", "Steal", static t => t.Steal);

        _coreUtilization = new SensorHandle[count];
        for (var i = 0; i < count; i++)
        {
            _coreUtilization[i] = registrar.AddSensor(new SensorInfo(ComponentIds.CpuPackage(info.GetPackage(i)),
                CoreKey(i, "utilization"), CoreName(i), SensorKind.Utilization, SensorRole.CpuCoreUtilization));
        }

        if (_frequency is not null)
        {
            _averageClock = registrar.AddSensor(new SensorInfo(ComponentIds.Cpu, "clock", "Average clock",
                SensorKind.Clock, SensorRole.CpuAverageClock));
            _coreClock = new SensorHandle[count];
            for (var i = 0; i < count; i++)
            {
                _coreClock[i] = registrar.AddSensor(new SensorInfo(ComponentIds.CpuPackage(info.GetPackage(i)),
                    CoreKey(i, "clock"), CoreName(i) + " clock", SensorKind.Clock, SensorRole.CpuCoreClock));
            }
        }
        else
        {
            _coreClock = [];
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (!_source.TryReadTimes(_current))
        {
            return SampleStatus.Failed;
        }

        if (!context.IsFirstSample)
        {
            WriteUtilization(writer);
        }

        _current.AsSpan().CopyTo(_previous);

        if (_frequency is not null && _frequency.TryReadFrequencies(_hertz))
        {
            WriteClocks(writer);
        }

        return SampleStatus.Ok;
    }

    public void Dispose()
    {
        // The source is owned by PlatformServices.
    }

    private void WriteUtilization(SensorWriter writer)
    {
        CpuTimes total = default;
        var anyValid = false;
        for (var i = 0; i < _current.Length; i++)
        {
            if (CpuMath.TryDelta(_previous[i], _current[i], out var delta))
            {
                writer.Set(_coreUtilization[i], CpuMath.Utilization(delta));
                CpuMath.Accumulate(ref total, delta);
                anyValid = true;
            }
        }

        if (!anyValid)
        {
            return;
        }

        writer.Set(_totalUtilization, CpuMath.Utilization(total));
        foreach (var part in _breakdown)
        {
            writer.Set(part.Handle, CpuMath.Share(total, part.Select));
        }
    }

    private void WriteClocks(SensorWriter writer)
    {
        double sum = 0;
        var known = 0;
        for (var i = 0; i < _hertz.Length; i++)
        {
            var hertz = _hertz[i];
            writer.Set(_coreClock[i], hertz);
            if (double.IsFinite(hertz))
            {
                sum += hertz;
                known++;
            }
        }

        writer.Set(_averageClock, known == 0 ? double.NaN : sum / known);
    }

    private void AddBreakdown(ISensorRegistrar registrar, CpuTimeFields supported, CpuTimeFields required, string key,
        string name, Func<CpuTimes, ulong> select)
    {
        // A share needs the category itself and idle; without idle the total is not the whole interval.
        if ((supported & required) == 0 || (supported & CpuTimeFields.Idle) == 0)
        {
            return;
        }

        var handle = registrar.AddSensor(new SensorInfo(ComponentIds.Cpu, key, name, SensorKind.Utilization));
        _breakdown.Add(new Breakdown(handle, select));
    }

    private static string CoreKey(int index, string suffix) =>
        string.Create(CultureInfo.InvariantCulture, $"core/{index}/{suffix}");

    private static string CoreName(int index) => string.Create(CultureInfo.InvariantCulture, $"Core {index}");

    private readonly record struct Breakdown(SensorHandle Handle, Func<CpuTimes, ulong> Select);
}

/// <summary>CPU time arithmetic shared by every platform.</summary>
public static class CpuMath
{
    /// <summary>
    /// Time spent in each category between two readings of one processor. False when the previous reading was the
    /// all-zero "offline" marker (the delta would be all time since boot), when a counter went backwards, or when
    /// no time passed: no value is better than a wrong one.
    /// </summary>
    public static bool TryDelta(in CpuTimes previous, in CpuTimes current, out CpuTimes delta)
    {
        delta = default;
        if (previous.Total == 0 || current.User < previous.User || current.Nice < previous.Nice || current.System < previous.System ||
            current.Idle < previous.Idle || current.IoWait < previous.IoWait || current.Irq < previous.Irq ||
            current.SoftIrq < previous.SoftIrq || current.Steal < previous.Steal)
        {
            return false;
        }

        delta.User = current.User - previous.User;
        delta.Nice = current.Nice - previous.Nice;
        delta.System = current.System - previous.System;
        delta.Idle = current.Idle - previous.Idle;
        delta.IoWait = current.IoWait - previous.IoWait;
        delta.Irq = current.Irq - previous.Irq;
        delta.SoftIrq = current.SoftIrq - previous.SoftIrq;
        delta.Steal = current.Steal - previous.Steal;
        return delta.Total > 0;
    }

    /// <summary>Busy share of an interval in percent, or NaN if the interval is empty.</summary>
    public static double Utilization(in CpuTimes delta)
    {
        var total = delta.Total;
        return total == 0 ? double.NaN : Math.Clamp(100.0 * (total - delta.IdleTotal) / total, 0, 100);
    }

    /// <summary>Share of one time category in percent of an interval, or NaN if the interval is empty.</summary>
    public static double Share(in CpuTimes delta, Func<CpuTimes, ulong> select)
    {
        ArgumentNullException.ThrowIfNull(select);
        var total = delta.Total;
        return total == 0 ? double.NaN : Math.Clamp(100.0 * select(delta) / total, 0, 100);
    }

    /// <summary>
    /// A process's share of the whole machine in percent: CPU time used in the interval divided by the processor time
    /// that was available (elapsed × logical processors). NaN when the counter went backwards or no time passed.
    /// </summary>
    /// <remarks>
    /// Clamped to 0–100: the OS updates CPU time at clock-tick granularity, so a fully busy process can show a
    /// slightly larger delta than the wall-clock interval.
    /// </remarks>
    public static double ProcessShare(ulong previousTicks, ulong currentTicks, TimeSpan elapsed, int logicalProcessors)
    {
        if (currentTicks < previousTicks || elapsed <= TimeSpan.Zero || logicalProcessors < 1)
        {
            return double.NaN;
        }

        var available = (double)elapsed.Ticks * logicalProcessors;
        return Math.Clamp((currentTicks - previousTicks) / available * 100.0, 0, 100);
    }

    public static void Accumulate(ref CpuTimes sum, in CpuTimes value)
    {
        sum.User += value.User;
        sum.Nice += value.Nice;
        sum.System += value.System;
        sum.Idle += value.Idle;
        sum.IoWait += value.IoWait;
        sum.Irq += value.Irq;
        sum.SoftIrq += value.SoftIrq;
        sum.Steal += value.Steal;
    }
}
