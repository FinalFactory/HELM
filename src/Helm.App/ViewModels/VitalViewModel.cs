using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels;

/// <summary>
/// One vital of the Overview as a graph card (spec section 6): colour dot and micro label, the big current value with
/// unit (and an optional muted suffix such as "/ 64.0 GiB"), a sub-line, and the vital's history on the page's shared
/// time axis and cursor. An optional second sensor of the same unit is drawn as a thinner line (upload, disk writes).
/// A vital this machine has no sensor for shows <see cref="EmptyText"/> instead of an empty graph.
/// </summary>
public sealed partial class VitalViewModel : ObservableObject
{
    public VitalViewModel(string key, string label, Color color, IHistoryReader history, string emptyText)
    {
        ArgumentNullException.ThrowIfNull(label);
        Key = key;
        Label = label.ToUpperInvariant();
        Color = color;
        Brush = MetricPalette.Brush(color);
        // The second line is the same metric's other direction: the same hue, quieter.
        SecondaryColor = Color.FromArgb(0x99, color.R, color.G, color.B);
        SecondaryBrush = MetricPalette.Brush(SecondaryColor);
        History = history;
        EmptyText = emptyText;
    }

    /// <summary>Settings key ("cpu", "memory", "gpu", "network", "disk").</summary>
    public string Key { get; }

    /// <summary>Upper-case micro label.</summary>
    public string Label { get; }

    public Color Color { get; }

    public IBrush Brush { get; }

    /// <summary>Colour of the second, thinner line.</summary>
    public Color SecondaryColor { get; }

    public IBrush SecondaryBrush { get; }

    public IHistoryReader History { get; }

    /// <summary>Why the card has no graph on this machine ("No GPU sensors on this machine.").</summary>
    public string EmptyText { get; }

    /// <summary>Legend of the main line ("down"); null when there is no second line.</summary>
    public string? PrimaryLegend { get; init; }

    /// <summary>Legend of the second line ("up").</summary>
    public string? SecondaryLegend { get; init; }

    /// <summary>Bottom of the value axis.</summary>
    public double Minimum { get; init; }

    /// <summary>Cursor text of a value ("12.4 GiB").</summary>
    public Func<double, string>? ValueFormat { get; init; }

    /// <summary>Value-axis labels; null uses <see cref="ValueFormat"/>.</summary>
    public Func<double, string>? AxisFormat { get; init; }

    /// <summary>Top of the auto-scaled axis for a peak, round in the displayed unit; null uses the decimal default.</summary>
    public Func<double, double>? ScaleCeiling { get; init; }

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string Unit { get; private set; } = "";

    /// <summary>Muted text after the unit ("/ 64.0 GiB"); empty for most vitals.</summary>
    [ObservableProperty]
    public partial string Suffix { get; private set; } = "";

    [ObservableProperty]
    public partial string Sub { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial SensorId? Sensor { get; private set; }

    [ObservableProperty]
    public partial SensorId? SecondarySensor { get; private set; }

    /// <summary>Top of the value axis, NaN to scale to the data.</summary>
    [ObservableProperty]
    public partial double Maximum { get; private set; } = double.NaN;

    /// <summary>Whether there is a sensor to draw; false shows <see cref="EmptyText"/>.</summary>
    [ObservableProperty]
    public partial bool HasData { get; private set; } = true;

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    [ObservableProperty]
    public partial TimeAxis Axis { get; set; } = TimeAxis.Default;

    [ObservableProperty]
    public partial GraphCursor? Cursor { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<GraphMarker> Markers { get; set; } = [];

    [ObservableProperty]
    public partial ICommand? MarkerCommand { get; set; }

    /// <summary>Whether a legend is shown (a second line is drawn).</summary>
    public bool HasLegend => PrimaryLegend is not null && SecondaryLegend is not null;

    /// <param name="value">Headline value.</param>
    /// <param name="sub">Sub-line.</param>
    /// <param name="sensor">The graph's sensor; null when this machine has none.</param>
    /// <param name="secondary">The thinner second line's sensor, if any.</param>
    /// <param name="now">The latest sample's time.</param>
    /// <param name="known">False before the first sample: a missing sensor is then not yet known to be missing.</param>
    /// <param name="maximum">Top of the value axis, NaN to scale to the data.</param>
    /// <param name="suffix">Muted text after the unit.</param>
    internal void Set(FormattedValue value, string sub, SensorId? sensor, SensorId? secondary, DateTimeOffset now,
        bool known, double maximum = double.NaN, string suffix = "")
    {
        Value = value.Number;
        Unit = value.Unit;
        Suffix = suffix;
        Sub = sub;
        Sensor = sensor;
        SecondarySensor = secondary;
        Maximum = maximum;
        HasData = sensor is not null || !known;
        Now = now;
    }
}
