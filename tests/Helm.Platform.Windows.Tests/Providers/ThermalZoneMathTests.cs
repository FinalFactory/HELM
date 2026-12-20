using Helm.Platform.Windows.Providers;

namespace Helm.Platform.Windows.Tests.Providers;

public class ThermalZoneMathTests
{
    [Theory]
    [InlineData(3032, true, 30.05)]
    [InlineData(2732, true, 0.05)]
    [InlineData(303, false, 29.85)]
    public void ToCelsius_converts_kelvin(double raw, bool tenths, double expected) =>
        Assert.Equal(expected, ThermalZoneMath.ToCelsius(raw, tenths), 9);

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(double.NaN, true)]
    public void ToCelsius_rejects_impossible_values(double raw, bool tenths) =>
        Assert.True(double.IsNaN(ThermalZoneMath.ToCelsius(raw, tenths)));
}
