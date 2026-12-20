using Helm.Platform.Windows.Providers.Emi;

namespace Helm.Platform.Windows.Tests.Providers.Emi;

public class EnergyMeterMathTests
{
    [Fact]
    public void Picowatt_hours_convert_to_joules()
    {
        Assert.Equal(3.6e-9, EnergyMeterMath.ToJoules(1), tolerance: 1e-20);
        // 1 Wh = 1e12 pWh = 3600 J.
        Assert.Equal(3600, EnergyMeterMath.ToJoules(1_000_000_000_000), 9);
        Assert.Equal(0, EnergyMeterMath.ToJoules(0));
    }

    [Fact]
    public void Power_is_energy_delta_over_meter_time_delta()
    {
        // Measured in the research (docs/research/hardware-sensors.md section 1): 31,030,866,667 pWh over 1,007 ms.
        var rate = default(EnergyMeterRate);
        Assert.True(double.IsNaN(rate.Update(1_000_000_000_000, 259_317_199_157, reset: false)));

        var watts = rate.Update(1_000_000_000_000 + 31_030_866_667, 259_317_199_157 + 10_070_000, reset: false);

        Assert.Equal(110.93, watts, 2);
    }

    [Fact]
    public void Exactly_one_watt()
    {
        // 1 W for 1 s = 1 J = 1 / 3.6e-9 pWh.
        var rate = default(EnergyMeterRate);
        _ = rate.Update(0, 0, reset: false);
        Assert.Equal(1.0, rate.Update(277_777_778, 10_000_000, reset: false), 6);
    }

    [Fact]
    public void Reset_only_primes()
    {
        var rate = default(EnergyMeterRate);
        _ = rate.Update(1_000, 10, reset: false);
        Assert.True(double.IsNaN(rate.Update(2_000_000_000UL, 10_000_010, reset: true)));
        Assert.Equal(1.0, rate.Update(2_000_000_000UL + 277_777_778, 20_000_010, reset: false), 6);
    }

    [Fact]
    public void Clock_that_does_not_advance_gives_no_power()
    {
        var rate = default(EnergyMeterRate);
        _ = rate.Update(1_000, 500, reset: false);
        Assert.True(double.IsNaN(rate.Update(2_000, 500, reset: false)));
        Assert.True(double.IsNaN(rate.Update(3_000, 400, reset: false)));
    }

    [Fact]
    public void Counter_that_goes_backwards_gives_no_power()
    {
        var rate = default(EnergyMeterRate);
        _ = rate.Update(5_000, 100, reset: false);
        Assert.True(double.IsNaN(rate.Update(4_000, 200, reset: false)));
        Assert.True(rate.Update(4_000 + 277_777_778, 10_000_200, reset: false) is > 0.99 and < 1.01);
    }

    [Fact]
    public void Elapsed_is_in_100ns_ticks()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), EnergyMeterMath.Elapsed(5, 10_000_005));
        Assert.Equal(TimeSpan.Zero, EnergyMeterMath.Elapsed(10, 10));
        Assert.Equal(TimeSpan.Zero, EnergyMeterMath.Elapsed(10, 5));
        Assert.Equal(TimeSpan.Zero, EnergyMeterMath.Elapsed(0, ulong.MaxValue));
    }
}
