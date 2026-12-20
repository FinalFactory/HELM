namespace Helm.Core.Sensors;

/// <summary>A formatted value split for layout: the mockup sets the number large and the unit small.</summary>
/// <param name="Number">The number (or <see cref="SensorFormatter.NotAvailable"/>, or a composite like "2d 4h 12m").</param>
/// <param name="Unit">The unit with its prefix ("GiB", "Mbit/s", "°C"), or empty.</param>
public readonly record struct FormattedValue(string Number, string Unit)
{
    public bool IsAvailable => Number != SensorFormatter.NotAvailable;

    public override string ToString() => Unit.Length == 0 ? Number : Number + " " + Unit;
}

/// <summary>User display choices that change how values are printed (Settings → Display).</summary>
/// <param name="DataRatesInBits">Show byte rates as bit rates (network: "Mbit/s").</param>
/// <param name="Fahrenheit">Show temperatures in °F.</param>
public sealed record FormatOptions(bool DataRatesInBits = false, bool Fahrenheit = false)
{
    public static FormatOptions Default { get; } = new();
}

/// <summary>
/// Turns sensor values into display text. The one place where units are scaled, converted and printed, so every
/// view shows the same value the same way.
/// </summary>
public static class SensorFormatter
{
    /// <summary>Text shown for an unavailable value. A dash, never a zero.</summary>
    public const string NotAvailable = "—";

    private static readonly string[] BytePrefixes = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
    private static readonly string[] SiPrefixes = ["", "k", "M", "G", "T"];

    public static string Format(SensorValue value, SensorUnit unit, FormatOptions? options = null) =>
        FormatParts(value, unit, options).ToString();

    public static string Format(SensorValue value, SensorDescriptor sensor, FormatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return Format(value, sensor.Unit, options);
    }

    /// <summary>Formats into number and unit separately.</summary>
    public static FormattedValue FormatParts(SensorValue value, SensorUnit unit, FormatOptions? options = null)
    {
        if (!value.TryGet(out var v))
        {
            return new FormattedValue(NotAvailable, "");
        }

        options ??= FormatOptions.Default;
        return unit switch
        {
            SensorUnit.Percent => new(Number(v, 1), "%"),
            SensorUnit.Celsius when options.Fahrenheit => new(Number((v * 9 / 5) + 32, 1), "°F"),
            SensorUnit.Celsius => new(Number(v, 1), "°C"),
            SensorUnit.Hertz => Si(v, "Hz"),
            SensorUnit.Watt => new(Number(v, 1), "W"),
            SensorUnit.Volt => new(Number(v, 3), "V"),
            SensorUnit.Ampere => new(Number(v, 2), "A"),
            SensorUnit.RevolutionsPerMinute => new(Number(v, 0), "RPM"),
            SensorUnit.Byte => Bytes(v, ""),
            SensorUnit.BytePerSecond when options.DataRatesInBits => Si(v * 8, "bit/s"),
            SensorUnit.BytePerSecond => Bytes(v, "/s"),
            SensorUnit.Joule => Si(v, "J"),
            SensorUnit.Second => Duration(v),
            SensorUnit.Count => new(Number(v, 0), ""),
            SensorUnit.PerSecond => Si(v, "/s"),
            _ => new(Number(v, 2), ""),
        };
    }

    /// <summary>
    /// A duration in a sentence: "0.4 s", "12.0 s", "3 min 20 s", "2 h 5 min", "3 d 4 h". Used by incident sentences and
    /// anything else that states how long something lasted. Negative durations read as zero; NaN-like spans do not
    /// exist for <see cref="TimeSpan"/>.
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        if (duration < TimeSpan.FromMinutes(1))
        {
            return duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        }

        if (duration < TimeSpan.FromHours(1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalMinutes} min {duration.Seconds} s");
        }

        return duration < TimeSpan.FromDays(1)
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalHours} h {duration.Minutes} min")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalDays} d {duration.Hours} h");
    }

    private static string Number(double value, int decimals) =>
        value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static FormattedValue Bytes(double value, string suffix)
    {
        var index = 0;
        var magnitude = Math.Abs(value);
        while (magnitude >= 1024 && index < BytePrefixes.Length - 1)
        {
            magnitude /= 1024;
            value /= 1024;
            index++;
        }

        return new(Number(value, index == 0 ? 0 : 1), BytePrefixes[index] + suffix);
    }

    private static FormattedValue Si(double value, string unit)
    {
        var index = 0;
        var magnitude = Math.Abs(value);
        while (magnitude >= 1000 && index < SiPrefixes.Length - 1)
        {
            magnitude /= 1000;
            value /= 1000;
            index++;
        }

        return new(Number(value, index == 0 ? 0 : 2), SiPrefixes[index] + unit);
    }

    private static FormattedValue Duration(double seconds)
    {
        if (Math.Abs(seconds) < 60)
        {
            return new(Number(seconds, seconds < 10 ? 3 : 1), "s");
        }

        var span = TimeSpan.FromSeconds(seconds);
        return new(span.TotalDays >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalDays}d {span.Hours}h {span.Minutes}m")
            : string.Create(CultureInfo.InvariantCulture, $"{span.Hours}h {span.Minutes}m {span.Seconds}s"), "");
    }
}
