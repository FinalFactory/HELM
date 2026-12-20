using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// A page's current <see cref="ValueFormatter"/> behind a stable reference. Formatting delegates handed to graphs read
/// <see cref="Current"/> when they run, so a unit change in the settings applies without rebuilding the graphs.
/// All formatting still goes through <see cref="ValueFormatter"/>.
/// </summary>
public sealed class PageFormatter(ValueFormatter current)
{
    public ValueFormatter Current { get; set; } = current;

    /// <summary>A sensor's value, or a dash when there is no sensor.</summary>
    public FormattedValue Format(SensorValue value, SensorDescriptor? sensor) =>
        sensor is null ? ValueFormatter.NotAvailable : Current.Format(value, sensor);

    /// <summary>Cursor text for a graph of <paramref name="sensor"/> ("34.5 %", "1.2 Mbit/s").</summary>
    public Func<double, string> ForSensor(SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return value => Current.Format(new SensorValue(value), sensor).ToString();
    }

    /// <summary>
    /// Value-axis labels for a graph of <paramref name="sensor"/>: bare numbers for percentages, round values without
    /// fixed decimals otherwise ("1 GiB/s", "800 Mbit/s").
    /// </summary>
    public Func<double, string> ForAxis(SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return value => Current.FormatAxis(value, sensor);
    }

    /// <summary>The top of an auto-scaled axis for <paramref name="sensor"/>, round in the unit shown.</summary>
    public Func<double, double> ForScale(SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        return peak => Current.ScaleCeiling(peak, sensor);
    }
}
