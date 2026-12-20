using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.History;

/// <summary>
/// One sensor's graph on the History page: one unit per graph (spec section 4), drawn on the page's shared
/// <see cref="HistoryTimeline"/>. The header shows the latest value, or the values at the pinned moments.
/// </summary>
public sealed partial class HistoryGraphViewModel : ObservableObject
{
    private readonly ValueFormatter _formatter;
    private readonly Action<HistoryGraphViewModel> _remove;

    internal HistoryGraphViewModel(HistoryTimeline timeline, SensorDescriptor sensor, string title, Color color,
        double maximum, ValueFormatter formatter, Action<HistoryGraphViewModel> remove)
    {
        Timeline = timeline;
        Descriptor = sensor;
        Title = title.ToUpperInvariant();
        Color = color;
        Brush = MetricPalette.Brush(color);
        Maximum = maximum;
        _formatter = formatter;
        _remove = remove;
        ValueFormat = Format;
        AxisFormat = sensor.Unit == SensorUnit.Percent ? FormatPercentAxis : Format;
    }

    public HistoryTimeline Timeline { get; }

    public SensorDescriptor Descriptor { get; }

    public SensorId Sensor => Descriptor.Id;

    /// <summary>Upper-case micro label ("CPU · TOTAL").</summary>
    public string Title { get; }

    /// <summary>The metric colour of the sensor's component, or a neutral grey-blue for everything else.</summary>
    public Color Color { get; }

    public IBrush Brush { get; }

    /// <summary>Top of the value axis: 100 for shares, installed memory for memory used, NaN to scale to the data.</summary>
    public double Maximum { get; }

    public Func<double, string> ValueFormat { get; }

    public Func<double, string> AxisFormat { get; }

    /// <summary>Latest value, a dash when unavailable.</summary>
    [ObservableProperty]
    public partial string ValueText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Value at pin A, or null without pin A.</summary>
    [ObservableProperty]
    public partial string? PinAText { get; private set; }

    [ObservableProperty]
    public partial string? PinBText { get; private set; }

    [ObservableProperty]
    public partial bool HasPins { get; private set; }

    public string Format(double value) => _formatter.Format(new SensorValue(value), Descriptor).ToString();

    internal void SetLatest(SensorValue value) =>
        ValueText = _formatter.Format(value, Descriptor).ToString();

    internal void SetPins(string? a, string? b)
    {
        PinAText = a;
        PinBText = b;
        HasPins = a is not null;
    }

    [RelayCommand]
    private void Remove() => _remove(this);

    private string FormatPercentAxis(double value) => _formatter.FormatAxis(value, SensorUnit.Percent);
}
