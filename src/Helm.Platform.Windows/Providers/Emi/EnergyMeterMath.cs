using Helm.Core.Sensors;

namespace Helm.Platform.Windows.Providers.Emi;

/// <summary>Unit conversions of the Energy Meter Interface. Pure, so testable on any OS.</summary>
internal static class EnergyMeterMath
{
    /// <summary>1 pWh = 1e-12 W x 3600 s = 3.6e-9 J.</summary>
    public const double JoulesPerPicowattHour = 3.6e-9;

    /// <summary>A cumulative EMI energy reading (picowatt-hours) in joules.</summary>
    public static double ToJoules(ulong picowattHours) => picowattHours * JoulesPerPicowattHour;

    /// <summary>
    /// The time between two EMI <c>AbsoluteTime</c> stamps (100 ns units, the same as <see cref="TimeSpan"/> ticks);
    /// zero when the clock did not advance, so <see cref="CounterRate"/> reports no rate.
    /// </summary>
    public static TimeSpan Elapsed(ulong previous100ns, ulong current100ns) =>
        current100ns > previous100ns && current100ns - previous100ns <= long.MaxValue
            ? TimeSpan.FromTicks((long)(current100ns - previous100ns))
            : TimeSpan.Zero;
}

/// <summary>
/// Average power of one EMI channel between two measurements: energy delta over the meter's own time delta. The meter's
/// timestamps are used instead of the sampler's because they are taken with the energy reading, so jitter between the
/// sampling tick and the IOCTL does not distort the result.
/// </summary>
/// <remarks>Mutable struct: keep it in an array element and never copy it.</remarks>
internal struct EnergyMeterRate
{
    private CounterRate _energy;
    private ulong _previousTime;
    private bool _hasTime;

    /// <summary>Records a measurement and returns the average power in watts since the previous one.</summary>
    /// <param name="picowattHours">Cumulative <c>AbsoluteEnergy</c>.</param>
    /// <param name="time100ns">Cumulative <c>AbsoluteTime</c>.</param>
    /// <param name="reset">Discard the previous measurement and only prime (first sample, after a failure).</param>
    /// <returns>Watts, or NaN on the first measurement, when the counter went backwards or no time elapsed.</returns>
    public double Update(ulong picowattHours, ulong time100ns, bool reset)
    {
        var elapsed = _hasTime && !reset ? EnergyMeterMath.Elapsed(_previousTime, time100ns) : TimeSpan.Zero;
        _previousTime = time100ns;
        _hasTime = true;

        // CounterRate yields pWh per second; times J/pWh gives J/s = W.
        return _energy.Update(picowattHours, elapsed, reset) * EnergyMeterMath.JoulesPerPicowattHour;
    }
}
