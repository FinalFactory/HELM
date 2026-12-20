using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers.D3dkmt;

/// <summary>Which D3DKMT performance values an adapter really reports.</summary>
[Flags]
internal enum GpuPerfSensors
{
    None = 0,
    Temperature = 1 << 0,
    Fan = 1 << 1,
    MemoryClock = 1 << 2,
    EngineClock = 1 << 3,
    EngineVoltage = 1 << 4,
}

/// <summary>Conversions and support decisions for D3DKMT adapter performance data. Pure, so testable on any OS.</summary>
internal static class GpuPerfMath
{
    /// <summary>
    /// <c>Temperature</c> (tenths of a degree Celsius) in °C. Zero means the driver does not report it: no GPU that is
    /// running sits at exactly 0.0 °C, and drivers without a sensor leave the field zero.
    /// </summary>
    public static double ToCelsius(uint deciCelsius) => deciCelsius == 0 ? double.NaN : deciCelsius / 10.0;

    /// <summary>Engine voltage in millivolts to volts; zero means not reported.</summary>
    public static double ToVolts(uint millivolts) => millivolts == 0 ? double.NaN : millivolts / 1000.0;

    /// <summary>
    /// What to declare, from the readings at discovery. A value is declared only when the driver shows that it reports
    /// it: a non-zero reading, or a non-zero maximum in the capabilities (a fan that is stopped at idle reads 0 rpm but
    /// has a maximum, so it is declared and its 0 is real). The power field is never declared: the header gives it as
    /// "tenths of a percentage" without saying of what, and on the RTX 4090 it does not match board power over the
    /// power limit (3.3-3.6 % vs 18.2 W / 450 W = 4.0 %).
    /// </summary>
    /// <param name="perf">The adapter's performance data.</param>
    /// <param name="caps">Its capabilities, or null when the query failed.</param>
    /// <param name="node">Performance data of node 0, or null when the query failed.</param>
    public static GpuPerfSensors Supported(in D3dkmtAdapterPerfData perf, D3dkmtAdapterPerfDataCaps? caps,
        D3dkmtNodePerfData? node)
    {
        var supported = GpuPerfSensors.None;
        if (perf.Temperature > 0 || caps is { TemperatureMax: > 0 })
        {
            supported |= GpuPerfSensors.Temperature;
        }

        if (perf.FanRpm > 0 || caps is { MaxFanRpm: > 0 })
        {
            supported |= GpuPerfSensors.Fan;
        }

        if (perf.MemoryFrequency > 0 || perf.MaxMemoryFrequency > 0)
        {
            supported |= GpuPerfSensors.MemoryClock;
        }

        if (node is { } engine)
        {
            if (engine.Frequency > 0 || engine.MaxFrequency > 0)
            {
                supported |= GpuPerfSensors.EngineClock;
            }

            if (engine.Voltage > 0)
            {
                supported |= GpuPerfSensors.EngineVoltage;
            }
        }

        return supported;
    }
}
