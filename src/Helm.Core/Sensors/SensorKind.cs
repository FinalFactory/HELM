namespace Helm.Core.Sensors;

/// <summary>
/// What a sensor measures. The kind fixes the unit (see <see cref="SensorKindExtensions.GetUnit"/>),
/// so a value can never be stored in a unit that disagrees with its kind.
/// </summary>
/// <remarks>Append new members at the end: values are persisted.</remarks>
public enum SensorKind : byte
{
    /// <summary>Share of capacity in use, 0–100 %.</summary>
    Utilization,

    /// <summary>Temperature in degrees Celsius.</summary>
    Temperature,

    /// <summary>Clock or frequency in hertz.</summary>
    Clock,

    /// <summary>Power in watts. Negative values mean the device delivers power (for example a discharging battery).</summary>
    Power,

    /// <summary>Electric potential in volts.</summary>
    Voltage,

    /// <summary>Electric current in amperes.</summary>
    Current,

    /// <summary>Fan speed in revolutions per minute.</summary>
    FanSpeed,

    /// <summary>
    /// Fan or pump duty cycle in percent of maximum, usually 0–100 %. Some devices report targets above 100 %
    /// (NVML documents this); values are stored as reported.
    /// </summary>
    FanControl,

    /// <summary>Amount of data in bytes (memory used, VRAM total, …).</summary>
    Data,

    /// <summary>Data throughput in bytes per second.</summary>
    DataRate,

    /// <summary>Energy in joules (cumulative counters, battery capacity).</summary>
    Energy,

    /// <summary>Fill level, 0–100 % (battery charge, disk space used).</summary>
    Level,

    /// <summary>Share of wall time that work was stalled, 0–100 % (for example Linux PSI).</summary>
    Pressure,

    /// <summary>A time span in seconds (latency, uptime, remaining battery time).</summary>
    Duration,

    /// <summary>A plain count (processes, threads, queue length).</summary>
    Count,

    /// <summary>Events per second (interrupts, context switches, I/O operations).</summary>
    Rate,
}

/// <summary>Physical unit of a sensor value. Derived from <see cref="SensorKind"/>; never stored separately.</summary>
public enum SensorUnit : byte
{
    Percent,
    Celsius,
    Hertz,
    Watt,
    Volt,
    Ampere,
    RevolutionsPerMinute,
    Byte,
    BytePerSecond,
    Joule,
    Second,
    Count,
    PerSecond,
}

public static class SensorKindExtensions
{
    /// <summary>The single canonical unit for values of this kind.</summary>
    public static SensorUnit GetUnit(this SensorKind kind) => kind switch
    {
        SensorKind.Utilization or SensorKind.FanControl or SensorKind.Level or SensorKind.Pressure => SensorUnit.Percent,
        SensorKind.Temperature => SensorUnit.Celsius,
        SensorKind.Clock => SensorUnit.Hertz,
        SensorKind.Power => SensorUnit.Watt,
        SensorKind.Voltage => SensorUnit.Volt,
        SensorKind.Current => SensorUnit.Ampere,
        SensorKind.FanSpeed => SensorUnit.RevolutionsPerMinute,
        SensorKind.Data => SensorUnit.Byte,
        SensorKind.DataRate => SensorUnit.BytePerSecond,
        SensorKind.Energy => SensorUnit.Joule,
        SensorKind.Duration => SensorUnit.Second,
        SensorKind.Count => SensorUnit.Count,
        SensorKind.Rate => SensorUnit.PerSecond,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
