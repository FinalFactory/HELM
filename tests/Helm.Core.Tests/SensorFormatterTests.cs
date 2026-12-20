using System.Globalization;
using Helm.Core.Sensors;

namespace Helm.Core.Tests;

public sealed class SensorFormatterTests
{
    [Theory]
    [InlineData(SensorUnit.Percent, 42.37, "42.4 %")]
    [InlineData(SensorUnit.Percent, 0, "0.0 %")]
    [InlineData(SensorUnit.Celsius, 65.04, "65.0 °C")]
    [InlineData(SensorUnit.Celsius, -5.26, "-5.3 °C")]
    [InlineData(SensorUnit.Watt, 120.56, "120.6 W")]
    [InlineData(SensorUnit.Watt, -15.04, "-15.0 W")]
    [InlineData(SensorUnit.Volt, 1.2, "1.200 V")]
    [InlineData(SensorUnit.Ampere, 3.14159, "3.14 A")]
    [InlineData(SensorUnit.RevolutionsPerMinute, 1234.4, "1234 RPM")]
    [InlineData(SensorUnit.Count, 12.6, "13")]
    [InlineData(SensorUnit.Count, 0, "0")]
    public void Plain_units(SensorUnit unit, double value, string expected)
    {
        Assert.Equal(expected, SensorFormatter.Format(new SensorValue(value), unit));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KiB")]
    [InlineData(1536, "1.5 KiB")]
    [InlineData(1048576, "1.0 MiB")]
    [InlineData(1073741824, "1.0 GiB")]
    [InlineData(1099511627776, "1.0 TiB")]
    [InlineData(1125899906842624, "1.0 PiB")]
    [InlineData(1152921504606846976, "1024.0 PiB")]
    [InlineData(-2048, "-2.0 KiB")]
    public void Bytes_scale_by_1024_up_to_pebibytes(double value, string expected)
    {
        Assert.Equal(expected, SensorFormatter.Format(new SensorValue(value), SensorUnit.Byte));
    }

    [Fact]
    public void Byte_rates_scale_like_bytes_with_a_per_second_suffix()
    {
        Assert.Equal("100 B/s", SensorFormatter.Format(new SensorValue(100), SensorUnit.BytePerSecond));
        Assert.Equal("2.0 KiB/s", SensorFormatter.Format(new SensorValue(2048), SensorUnit.BytePerSecond));
        Assert.Equal("12.5 MiB/s",
            SensorFormatter.Format(new SensorValue(12.5 * 1024 * 1024), SensorUnit.BytePerSecond));
    }

    [Theory]
    [InlineData(SensorUnit.Hertz, 999, "999 Hz")]
    [InlineData(SensorUnit.Hertz, 1000, "1.00 kHz")]
    [InlineData(SensorUnit.Hertz, 4_250_000_000, "4.25 GHz")]
    [InlineData(SensorUnit.Hertz, 3_600_000, "3.60 MHz")]
    [InlineData(SensorUnit.Joule, 1500, "1.50 kJ")]
    [InlineData(SensorUnit.Joule, 2.5e15, "2500.00 TJ")]
    [InlineData(SensorUnit.PerSecond, 2500, "2.50 k/s")]
    [InlineData(SensorUnit.PerSecond, 12, "12 /s")]
    [InlineData(SensorUnit.PerSecond, -1500, "-1.50 k/s")]
    public void Si_units_scale_by_1000(SensorUnit unit, double value, string expected)
    {
        Assert.Equal(expected, SensorFormatter.Format(new SensorValue(value), unit));
    }

    [Theory]
    [InlineData(0, "0.000 s")]
    [InlineData(0.0042, "0.004 s")]
    [InlineData(5, "5.000 s")]
    [InlineData(12.34, "12.3 s")]
    [InlineData(59.9, "59.9 s")]
    [InlineData(60, "0h 1m 0s")]
    [InlineData(3725, "1h 2m 5s")]
    [InlineData(86399, "23h 59m 59s")]
    [InlineData(86400, "1d 0h 0m")]
    [InlineData(90061, "1d 1h 1m")]
    [InlineData(-5, "-5.000 s")]
    public void Durations(double seconds, string expected)
    {
        Assert.Equal(expected, SensorFormatter.Format(new SensorValue(seconds), SensorUnit.Second));
    }

    [Fact]
    public void Unavailable_is_a_dash_for_every_unit()
    {
        foreach (var unit in Enum.GetValues<SensorUnit>())
        {
            Assert.Equal(SensorFormatter.NotAvailable, SensorFormatter.Format(SensorValue.Unavailable, unit));
        }

        Assert.Equal("—", SensorFormatter.NotAvailable);
    }

    [Fact]
    public void Every_unit_has_a_dedicated_format()
    {
        // The fallback prints two decimals without a unit; every defined unit must avoid it.
        var fallback = SensorFormatter.Format(new SensorValue(1.5), (SensorUnit)200);
        Assert.Equal("1.50", fallback);
        foreach (var unit in Enum.GetValues<SensorUnit>())
        {
            Assert.NotEqual(fallback, SensorFormatter.Format(new SensorValue(1.5), unit));
        }
    }

    [Fact]
    public void Descriptor_overload_uses_the_kind_unit()
    {
        var descriptor = new SensorDescriptor(new SensorId("cpu/clock"), 0,
            new SensorInfo(ComponentIds.Cpu, "clock", "Clock", SensorKind.Clock), "cpu");

        Assert.Equal("4.25 GHz", SensorFormatter.Format(new SensorValue(4.25e9), descriptor));
        Assert.Throws<ArgumentNullException>(() => SensorFormatter.Format(new SensorValue(1), null!));
    }

    [Fact]
    public void Formatting_ignores_the_current_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var invariant = SensorFormatter.Format(new SensorValue(1536.5), SensorUnit.Byte);
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(invariant, SensorFormatter.Format(new SensorValue(1536.5), SensorUnit.Byte));
        }
        catch (CultureNotFoundException)
        {
            // InvariantGlobalization may refuse named cultures; then the current culture cannot differ anyway.
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}

public sealed class SensorValueTests
{
    [Fact]
    public void Nan_is_unavailable_and_other_values_are_available()
    {
        Assert.False(SensorValue.Unavailable.IsAvailable);
        Assert.False(SensorValue.Unavailable.TryGet(out _));
        Assert.Equal("n/a", SensorValue.Unavailable.ToString());
        Assert.True(new SensorValue(0).TryGet(out var zero));
        Assert.Equal(0, zero);
        Assert.Equal("1.5", new SensorValue(1.5).ToString());
    }
}

public sealed class SensorFormatterPartsTests
{
    [Fact]
    public void Parts_split_number_and_unit()
    {
        var parts = SensorFormatter.FormatParts(new SensorValue(1536), SensorUnit.Byte);
        Assert.Equal(new FormattedValue("1.5", "KiB"), parts);
        Assert.Equal("1.5 KiB", parts.ToString());
    }

    [Fact]
    public void Byte_rates_can_be_shown_as_bit_rates_with_si_prefixes()
    {
        var options = new FormatOptions(DataRatesInBits: true);
        Assert.Equal(new FormattedValue("8.00", "Mbit/s"),
            SensorFormatter.FormatParts(new SensorValue(1_000_000), SensorUnit.BytePerSecond, options));
        Assert.Equal(new FormattedValue("800", "bit/s"),
            SensorFormatter.FormatParts(new SensorValue(100), SensorUnit.BytePerSecond, options));
    }

    [Fact]
    public void Temperatures_can_be_shown_in_fahrenheit()
    {
        Assert.Equal(new FormattedValue("212.0", "°F"), SensorFormatter.FormatParts(new SensorValue(100),
            SensorUnit.Celsius, new FormatOptions(Fahrenheit: true)));
    }

    [Fact]
    public void Unavailable_has_no_unit()
    {
        var parts = SensorFormatter.FormatParts(SensorValue.Unavailable, SensorUnit.Watt);
        Assert.False(parts.IsAvailable);
        Assert.Equal(SensorFormatter.NotAvailable, parts.ToString());
    }
}
