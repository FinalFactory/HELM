using Helm.App.Formatting;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests;

public sealed class ValueFormatterTests
{
    [Fact]
    public void Unavailable_values_are_a_dash_without_unit()
    {
        var value = ValueFormatter.Default.Format(SensorValue.Unavailable, SensorUnit.Percent);

        Assert.Equal(SensorFormatter.NotAvailable, value.Number);
        Assert.Equal("", value.Unit);
        Assert.False(value.IsAvailable);
        Assert.Equal(SensorFormatter.NotAvailable, ValueFormatter.Default.FormatNetworkRate(double.NaN).ToString());
    }

    [Fact]
    public void Values_are_split_into_number_and_unit_from_SensorFormatter()
    {
        var value = ValueFormatter.Default.Format(new SensorValue(23.66), SensorUnit.Percent);

        Assert.Equal("23.7", value.Number);
        Assert.Equal("%", value.Unit);
        Assert.Equal(SensorFormatter.Format(new SensorValue(23.66), SensorUnit.Percent), value.ToString());
    }

    [Fact]
    public void Network_rates_default_to_bits_with_si_prefixes()
    {
        // 5 150 000 bytes/s = 41.2 Mbit/s
        var value = ValueFormatter.Default.FormatNetworkRate(5_150_000);

        Assert.Equal("41.20", value.Number);
        Assert.Equal("Mbit/s", value.Unit);
        Assert.Equal("bit/s", ValueFormatter.Default.FormatNetworkRate(100).Unit);
    }

    [Fact]
    public void Network_rates_follow_the_bytes_setting()
    {
        var formatter = new ValueFormatter(NetworkUnit.BytesPerSecond);

        Assert.Equal(SensorFormatter.Format(new SensorValue(5_150_000), SensorUnit.BytePerSecond),
            formatter.FormatNetworkRate(5_150_000).ToString());
    }

    [Fact]
    public void Temperatures_follow_the_fahrenheit_setting()
    {
        var formatter = new ValueFormatter(temperatureUnit: TemperatureUnit.Fahrenheit);

        Assert.Equal("140.0 °F", formatter.Format(60, SensorUnit.Celsius).ToString());
        Assert.Equal("60.0 °C", ValueFormatter.Default.Format(60, SensorUnit.Celsius).ToString());
    }

    [Fact]
    public void Share_is_a_dash_when_either_part_is_missing()
    {
        Assert.Equal("50.0 %", ValueFormatter.Default.FormatShare(new SensorValue(1), new SensorValue(2)).ToString());
        Assert.False(ValueFormatter.Default.FormatShare(new SensorValue(1), SensorValue.Unavailable).IsAvailable);
        Assert.False(ValueFormatter.Default.FormatShare(new SensorValue(1), new SensorValue(0)).IsAvailable);
    }

    [Theory]
    [InlineData(10, "10 s")]
    [InlineData(60, "1 min")]
    [InlineData(600, "10 min")]
    [InlineData(5400, "90 min")]
    [InlineData(3600, "1 h")]
    [InlineData(86400, "24 h")]
    [InlineData(7 * 86400, "7 d")]
    public void Ages_read_like_axis_labels(double seconds, string expected)
    {
        Assert.Equal(expected, ValueFormatter.FormatAge(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Counts_intervals_and_uptime()
    {
        Assert.Equal("2 318", ValueFormatter.FormatCount(2318));
        Assert.Equal("1 s", ValueFormatter.FormatInterval(TimeSpan.FromSeconds(1)));
        Assert.Equal("500 ms", ValueFormatter.FormatInterval(TimeSpan.FromMilliseconds(500)));
        var now = new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("up 3d 4h 12m", ValueFormatter.FormatUptime(now - new TimeSpan(3, 4, 12, 0), now));
        Assert.Equal(SensorFormatter.NotAvailable, ValueFormatter.FormatUptime(null, now));
    }

    [Fact]
    public void Pairs_write_a_shared_unit_once()
    {
        var used = new FormattedValue("6.3", "GiB");
        var total = new FormattedValue("24.0", "GiB");

        Assert.Equal("6.3 / 24.0 GiB", ValueFormatter.FormatPair("", used, " / ", "", total));
        Assert.Equal("read 6.3 GiB · write 1.0 MiB",
            ValueFormatter.FormatPair("read ", used, " · ", "write ", new FormattedValue("1.0", "MiB")));
        Assert.Equal("6.3 GiB / —", ValueFormatter.FormatPair("", used, " / ", "", ValueFormatter.NotAvailable));
    }

    [Fact]
    public void Percent_axis_labels_are_whole_numbers()
    {
        Assert.Equal("100", ValueFormatter.Default.FormatAxis(100, SensorUnit.Percent));
        Assert.Equal("50", ValueFormatter.Default.FormatAxis(50, SensorUnit.Percent));
    }

    [Fact]
    public void Axis_tops_are_round_in_the_unit_the_axis_prints()
    {
        const double GiB = 1024.0 * 1024 * 1024;
        var bits = ValueFormatter.Default;
        var bytes = new ValueFormatter(NetworkUnit.BytesPerSecond);

        // The review's labels: "800.00 Mbit/s", "953.7 MiB/s", "62.8 GiB".
        var network = bits.NetworkScaleCeiling(90e6); // 720 Mbit/s peak
        Assert.Equal("1 Gbit/s", bits.FormatNetworkAxis(network));
        Assert.Equal("500 Mbit/s", bits.FormatNetworkAxis(network / 2));
        Assert.Equal("800 Mbit/s", bits.FormatNetworkAxis(100e6));
        var disk = ValueFormatter.ScaleCeiling(600 * 1024 * 1024, SensorUnit.BytePerSecond);
        Assert.Equal("1 GiB/s", bits.FormatAxis(disk, SensorUnit.BytePerSecond));
        Assert.Equal("512 MiB/s", bits.FormatAxis(disk / 2, SensorUnit.BytePerSecond));
        Assert.Equal("16 MiB/s", bytes.FormatNetworkAxis(bytes.NetworkScaleCeiling(14.9 * 1024 * 1024)));
        var memory = Graphs.GraphScale.NiceCeilingBinary(62.8 * GiB, threeHalves: true);
        Assert.Equal("64 GiB", bits.FormatAxis(memory, SensorUnit.Byte));
        Assert.Equal("32 GiB", bits.FormatAxis(memory / 2, SensorUnit.Byte));
        Assert.Equal(48 * GiB, Graphs.GraphScale.NiceCeilingBinary(47 * GiB, threeHalves: true));
        Assert.Equal(128 * GiB, Graphs.GraphScale.NiceCeilingBinary(125.6 * GiB));

        // Exact values stay, empty graphs keep an axis, a dash stays a dash.
        Assert.Equal(64 * GiB, Graphs.GraphScale.NiceCeilingBinary(64 * GiB));
        Assert.Equal(1, Graphs.GraphScale.NiceCeilingBinary(0));
        Assert.Equal(1, Graphs.GraphScale.NiceCeilingBinary(double.NaN));
        Assert.Equal("62.8 GiB", bits.FormatAxis(62.8 * GiB, SensorUnit.Byte));
        Assert.Equal("0 B/s", bits.FormatAxis(0, SensorUnit.BytePerSecond));
        Assert.Equal(SensorFormatter.NotAvailable, bits.FormatAxis(double.NaN, SensorUnit.Byte));
    }
}
