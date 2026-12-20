using System.Globalization;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Formatting;

/// <summary>
/// The UI's one formatter. It wraps <see cref="SensorFormatter"/> (which owns scaling, conversion and decimals) and
/// chooses the options from <see cref="DisplaySettings"/>: network rates in bits or bytes, temperatures in °C or °F.
/// Views never scale or print values themselves.
/// </summary>
public sealed class ValueFormatter
{
    private readonly FormatOptions _plain;
    private readonly FormatOptions _network;

    public ValueFormatter(NetworkUnit networkUnit = NetworkUnit.BitsPerSecond,
        TemperatureUnit temperatureUnit = TemperatureUnit.Celsius)
    {
        NetworkUnit = networkUnit;
        TemperatureUnit = temperatureUnit;
        var fahrenheit = temperatureUnit == TemperatureUnit.Fahrenheit;
        _plain = new FormatOptions(DataRatesInBits: false, Fahrenheit: fahrenheit);
        _network = new FormatOptions(DataRatesInBits: networkUnit == NetworkUnit.BitsPerSecond, Fahrenheit: fahrenheit);
    }

    public static ValueFormatter Default { get; } = new();

    /// <summary>A dash and no unit.</summary>
    public static FormattedValue NotAvailable { get; } = new(SensorFormatter.NotAvailable, "");

    public NetworkUnit NetworkUnit { get; }

    public TemperatureUnit TemperatureUnit { get; }

    public static ValueFormatter From(DisplaySettings display)
    {
        ArgumentNullException.ThrowIfNull(display);
        return new ValueFormatter(display.NetworkUnit, display.TemperatureUnit);
    }

    /// <summary>Formats a value in a sensor's canonical unit; temperatures follow the temperature setting.</summary>
    public FormattedValue Format(SensorValue value, SensorUnit unit) =>
        SensorFormatter.FormatParts(value, unit, _plain);

    public FormattedValue Format(double value, SensorUnit unit) => Format(new SensorValue(value), unit);

    /// <summary>Formats a sensor; network throughput follows the network unit setting.</summary>
    public FormattedValue Format(SensorValue value, SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return sensor.Unit == SensorUnit.BytePerSecond && IsNetwork(sensor)
            ? FormatNetworkRate(value)
            : Format(value, sensor.Unit);
    }

    /// <summary>A network rate in bytes per second, shown in bit/s (SI prefixes) or byte/s as the user chose.</summary>
    public FormattedValue FormatNetworkRate(SensorValue bytesPerSecond) =>
        SensorFormatter.FormatParts(bytesPerSecond, SensorUnit.BytePerSecond, _network);

    public FormattedValue FormatNetworkRate(double bytesPerSecond) => FormatNetworkRate(new SensorValue(bytesPerSecond));

    /// <summary>
    /// Two values joined by <paramref name="separator"/>, with the unit written once when both share it
    /// ("6.3 / 24.0 GiB", "read 14.1 · write 6.2 MiB/s"), so compact sub-lines fit a tile.
    /// </summary>
    public static string FormatPair(string firstLabel, FormattedValue first, string separator, string secondLabel,
        FormattedValue second)
    {
        ArgumentNullException.ThrowIfNull(firstLabel);
        ArgumentNullException.ThrowIfNull(separator);
        ArgumentNullException.ThrowIfNull(secondLabel);
        return first.IsAvailable && second.IsAvailable && first.Unit == second.Unit && first.Unit.Length > 0
            ? firstLabel + first.Number + separator + secondLabel + second.Number + " " + second.Unit
            : firstLabel + first + separator + secondLabel + second;
    }

    /// <summary>
    /// A value-axis label: percentages as whole numbers without the unit ("100", "50", "0", as in the mockup), other
    /// units like <see cref="Format(SensorValue, SensorUnit)"/> without trailing zeros ("64 GiB", "1 GiB/s",
    /// "62.8 GiB"): gridlines sit on round values (<see cref="ScaleCeiling"/>), so fixed decimals only add noise.
    /// </summary>
    public string FormatAxis(double value, SensorUnit unit)
    {
        if (unit == SensorUnit.Percent && !double.IsNaN(value))
        {
            return Math.Round(value).ToString(CultureInfo.InvariantCulture);
        }

        return WithoutTrailingZeros(Format(value, unit));
    }

    /// <summary>A value-axis label for a graph of <paramref name="sensor"/>: network rates in the user's unit.</summary>
    public string FormatAxis(double value, SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return sensor.Unit == SensorUnit.BytePerSecond && IsNetwork(sensor)
            ? FormatNetworkAxis(value)
            : FormatAxis(value, sensor.Unit);
    }

    /// <summary>The top of an auto-scaled axis for a graph of <paramref name="sensor"/>, round in the unit it prints.</summary>
    public double ScaleCeiling(double peak, SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return sensor.Unit == SensorUnit.BytePerSecond && IsNetwork(sensor)
            ? NetworkScaleCeiling(peak)
            : ScaleCeiling(peak, sensor.Unit);
    }

    /// <summary>A network-rate axis label in the user's unit, without trailing zeros ("800 Mbit/s", "1 Gbit/s").</summary>
    public string FormatNetworkAxis(double bytesPerSecond) => WithoutTrailingZeros(FormatNetworkRate(bytesPerSecond));

    /// <summary>
    /// The top of an auto-scaled axis for a peak of <paramref name="peak"/>, round in the unit the axis prints: bytes
    /// and byte rates in binary steps (<see cref="Graphs.GraphScale.NiceCeilingBinary"/>: "1 GiB/s", "512 MiB/s"),
    /// everything else in decimal steps (<see cref="Graphs.GraphScale.NiceCeiling"/>).
    /// </summary>
    public static double ScaleCeiling(double peak, SensorUnit unit) => unit is SensorUnit.Byte or SensorUnit.BytePerSecond
        ? Graphs.GraphScale.NiceCeilingBinary(peak)
        : Graphs.GraphScale.NiceCeiling(peak);

    /// <summary>
    /// The top of a network-rate axis: decimal in bits when rates show in bit/s ("800 Mbit/s" stays 800, a 720 Mbit/s
    /// peak gets "1 Gbit/s"), binary in bytes otherwise.
    /// </summary>
    public double NetworkScaleCeiling(double peakBytesPerSecond) => NetworkUnit == NetworkUnit.BitsPerSecond
        ? Graphs.GraphScale.NiceCeiling(peakBytesPerSecond * 8) / 8
        : Graphs.GraphScale.NiceCeilingBinary(peakBytesPerSecond);

    /// <summary>"800.00 Mbit/s" → "800 Mbit/s", "1.0 GiB" → "1 GiB", "62.8 GiB" unchanged; a dash stays a dash.</summary>
    private static string WithoutTrailingZeros(FormattedValue value)
    {
        var number = value.Number;
        if (number.Contains('.', StringComparison.Ordinal))
        {
            number = number.TrimEnd('0').TrimEnd('.');
        }

        return value.Unit.Length == 0 ? number : number + " " + value.Unit;
    }

    /// <summary><paramref name="part"/> as a share of <paramref name="whole"/>, or a dash when either is missing.</summary>
    public FormattedValue FormatShare(SensorValue part, SensorValue whole)
    {
        if (!part.TryGet(out var p) || !whole.TryGet(out var w) || w <= 0)
        {
            return NotAvailable;
        }

        return Format(new SensorValue(p / w * 100), SensorUnit.Percent);
    }

    /// <summary>A plain count with a space every three digits ("2 318"), as the status bar shows it.</summary>
    public static string FormatCount(long count) =>
        count.ToString("#,0", GroupedNumbers);

    /// <summary>A sampling interval: "1 s", "2.5 s", "500 ms".</summary>
    public static string FormatInterval(TimeSpan interval)
    {
        if (interval < TimeSpan.FromSeconds(1))
        {
            return ((long)Math.Round(interval.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture) + " ms";
        }

        return interval.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture) + " s";
    }

    /// <summary>
    /// An age or span as axis labels and the status bar show it: "10 s", "1 min", "90 min", "6 h", "24 h", "7 d".
    /// Hours are used up to 48 h because "24 h" reads better than "1 d" on a one-day axis.
    /// </summary>
    public static string FormatAge(TimeSpan age)
    {
        var seconds = Math.Round(age.TotalSeconds);
        if (seconds < 60)
        {
            return Integer(seconds) + " s";
        }

        if (seconds < 3600 || seconds % 3600 != 0)
        {
            var minutes = seconds / 60;
            return minutes == Math.Floor(minutes) ? Integer(minutes) + " min" : Integer(seconds) + " s";
        }

        var hours = seconds / 3600;
        if (hours <= 48 || hours % 24 != 0)
        {
            return Integer(hours) + " h";
        }

        return Integer(hours / 24) + " d";
    }

    /// <summary>Uptime for the title bar ("up 3d 4h 12m"), or a dash when the boot time is unknown.</summary>
    public static string FormatUptime(DateTimeOffset? bootTime, DateTimeOffset now)
    {
        if (bootTime is not { } boot || boot > now)
        {
            return SensorFormatter.NotAvailable;
        }

        return "up " + SensorFormatter.Format(new SensorValue((now - boot).TotalSeconds), SensorUnit.Second);
    }

    /// <summary>Wall-clock time of a moment, for the graph cursor ("14:03:12").</summary>
    public static string FormatClock(DateTimeOffset time) =>
        time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// A moment in local time relative to <paramref name="now"/>: the clock when it is the same day ("14:03:12"), with
    /// the date otherwise ("Oct 9 14:03:12"), and with the year when that differs too ("Oct 9 2025 14:03:12"). For
    /// pinned moments, zoom ranges, incidents and process start times.
    /// </summary>
    /// <param name="time">The moment.</param>
    /// <param name="now">The reference "today".</param>
    /// <param name="zone">Time zone of the display; null uses the local one (tests pass a fixed zone).</param>
    public static string FormatMoment(DateTimeOffset time, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(time, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone);
        var format = local.Date == today.Date ? "HH:mm:ss"
            : local.Year == today.Year ? "MMM d HH:mm:ss"
            : "MMM d yyyy HH:mm:ss";
        return local.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>Date and time to the minute in local time, sortable and unambiguous ("2026-10-07 07:48"): boot time.</summary>
    public static string FormatDateTime(DateTimeOffset time, TimeZoneInfo? zone = null) =>
        TimeZoneInfo.ConvertTime(time, zone ?? TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm",
            CultureInfo.InvariantCulture);

    /// <summary>
    /// How long something lasted, for people: "0.9 s", "12.0 s", "2 min 5 s", "1 h 20 min" (an incident's duration).
    /// The same text as the incident sentences (<see cref="SensorFormatter.FormatDuration"/>); a negative span (a
    /// clock that moved back) is a dash.
    /// </summary>
    public static string FormatSpan(TimeSpan span) =>
        span < TimeSpan.Zero ? SensorFormatter.NotAvailable : SensorFormatter.FormatDuration(span);

    /// <summary>
    /// How long ago, rounded to its largest whole unit: "now" (under a second), "40 s ago", "12 min ago", "3 h ago",
    /// "2 d ago". A negative age (a clock that moved back) reads "now".
    /// </summary>
    public static string FormatAgo(TimeSpan age)
    {
        if (age < TimeSpan.FromSeconds(1))
        {
            return "now";
        }

        var rounded = age < TimeSpan.FromMinutes(1) ? TimeSpan.FromSeconds(Math.Round(age.TotalSeconds))
            : age < TimeSpan.FromHours(1) ? TimeSpan.FromMinutes(Math.Round(age.TotalMinutes))
            : age < TimeSpan.FromDays(2) ? TimeSpan.FromHours(Math.Round(age.TotalHours))
            : TimeSpan.FromDays(Math.Round(age.TotalDays));
        return FormatAge(rounded) + " ago";
    }

    /// <summary>
    /// A small percentage with two decimals below 10 % ("0.08 %"), otherwise like
    /// <see cref="Format(SensorValue, SensorUnit)"/>. For the collector's own CPU share, whose budget is 0.1 % of a
    /// core and would read "0.0 %" with one decimal.
    /// </summary>
    public FormattedValue FormatSmallPercent(double percent)
    {
        if (!double.IsFinite(percent))
        {
            return NotAvailable;
        }

        return Math.Abs(percent) < 10
            ? new FormattedValue(percent.ToString("F2", CultureInfo.InvariantCulture), UnitSymbol(SensorUnit.Percent))
            : Format(percent, SensorUnit.Percent);
    }

    /// <summary>A short duration such as an average sampling tick: "0.42 ms", "12.5 ms", "1.25 s".</summary>
    public static FormattedValue FormatDuration(TimeSpan duration)
    {
        var milliseconds = duration.TotalMilliseconds;
        if (milliseconds < 0)
        {
            return NotAvailable;
        }

        if (milliseconds < 1000)
        {
            return new FormattedValue(milliseconds.ToString(milliseconds < 10 ? "F2" : "F1", CultureInfo.InvariantCulture),
                "ms");
        }

        return new FormattedValue(duration.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture), "s");
    }

    /// <summary>
    /// The symbol of a canonical unit without a prefix ("%", "°C", "B", "B/s", "W", "Hz"): the unit an alert threshold
    /// is entered in. Empty for plain counts.
    /// </summary>
    public static string UnitSymbol(SensorUnit unit) => SensorFormatter.FormatParts(new SensorValue(1), unit).Unit;

    /// <summary>
    /// What runs the collector, for the status bar and Settings → About: "collector: in-process · not elevated",
    /// "collector: service (pid 4120) · elevated"; demo sessions show their description only ("demo data").
    /// </summary>
    public static string FormatCollector(CollectorInfo collector)
    {
        ArgumentNullException.ThrowIfNull(collector);
        if (collector.Kind == CollectorKind.Demo)
        {
            return collector.Description;
        }

        return "collector: " + collector.Description + " · " + (collector.IsElevated ? "elevated" : "not elevated");
    }

    private static readonly NumberFormatInfo GroupedNumbers = new()
    {
        NumberGroupSeparator = " ",
        NumberGroupSizes = [3],
    };

    private static string Integer(double value) => ((long)value).ToString(CultureInfo.InvariantCulture);

    private static bool IsNetwork(SensorDescriptor sensor) =>
        sensor.Role is SensorRole.NetworkReceiveRate or SensorRole.NetworkSendRate or SensorRole.NetworkTotalReceiveRate
            or SensorRole.NetworkTotalSendRate ||
        sensor.Component == ComponentIds.Network ||
        sensor.Component.Value.StartsWith(ComponentIds.Network.Value + "/", StringComparison.Ordinal);
}
