using Helm.App.Formatting;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.Tests.Shell;

/// <summary>The formatter additions used by the status bar, Settings → About and the alert editor.</summary>
public sealed class ShellFormattingTests
{
    [Theory]
    [InlineData(0.07, "0.07", "%")]
    [InlineData(9.994, "9.99", "%")]
    [InlineData(12.34, "12.3", "%")]
    [InlineData(double.NaN, "—", "")]
    public void Small_percentages_keep_two_decimals(double value, string number, string unit)
    {
        var formatted = ValueFormatter.Default.FormatSmallPercent(value);
        Assert.Equal(number, formatted.Number);
        Assert.Equal(unit, formatted.Unit);
    }

    [Theory]
    [InlineData(0.42, "0.42 ms")]
    [InlineData(12.5, "12.5 ms")]
    [InlineData(1250, "1.25 s")]
    [InlineData(-1, "—")]
    public void Durations_read_in_milliseconds_below_a_second(double milliseconds, string text) =>
        Assert.Equal(text, ValueFormatter.FormatDuration(TimeSpan.FromMilliseconds(milliseconds)).ToString());

    [Theory]
    [InlineData(SensorUnit.Percent, "%")]
    [InlineData(SensorUnit.Celsius, "°C")]
    [InlineData(SensorUnit.Byte, "B")]
    [InlineData(SensorUnit.BytePerSecond, "B/s")]
    [InlineData(SensorUnit.Watt, "W")]
    [InlineData(SensorUnit.Hertz, "Hz")]
    [InlineData(SensorUnit.Count, "")]
    public void Unit_symbols_have_no_prefix(SensorUnit unit, string symbol) =>
        Assert.Equal(symbol, ValueFormatter.UnitSymbol(unit));

    [Fact]
    public void Collector_text_names_kind_and_rights()
    {
        Assert.Equal("collector: in-process · not elevated",
            ValueFormatter.FormatCollector(new CollectorInfo(CollectorKind.InProcess, false, "in-process")));
        Assert.Equal("collector: service (pid 4120) · elevated",
            ValueFormatter.FormatCollector(new CollectorInfo(CollectorKind.Remote, true, "service (pid 4120)")));
        Assert.Equal("demo data", ValueFormatter.FormatCollector(new CollectorInfo(CollectorKind.Demo, false, "demo data")));
    }
}
