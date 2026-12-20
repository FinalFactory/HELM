using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>A static fact as a label and a text ("Driver", "581.29").</summary>
public sealed record FactViewModel(string Label, string Value);

/// <summary>
/// A labelled live figure: one sensor ("Link speed 2.50 Gbit/s"), or a part of a whole that writes the unit once
/// ("Swap 1.2 / 16.0 GiB").
/// </summary>
public sealed partial class FigureViewModel : ObservableObject
{
    private readonly PageFormatter _formatter;

    public FigureViewModel(string label, SensorDescriptor sensor, PageFormatter formatter, SensorDescriptor? whole = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(formatter);
        Label = label;
        Sensor = sensor;
        Whole = whole;
        _formatter = formatter;
    }

    public string Label { get; }

    public SensorDescriptor Sensor { get; }

    /// <summary>The whole the value is a part of, or null.</summary>
    public SensorDescriptor? Whole { get; }

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    public void Update(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var value = _formatter.Format(snapshot[Sensor], Sensor);
        Value = Whole is null
            ? value.ToString()
            : ValueFormatter.FormatPair("", value, " / ", "", _formatter.Format(snapshot[Whole], Whole));
    }
}
