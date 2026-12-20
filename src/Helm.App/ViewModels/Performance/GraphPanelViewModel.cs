using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// One time graph with its header: an upper-case title, the current value and the sensor drawn on the page's shared
/// <see cref="GraphContext"/>. One sensor and therefore one unit per graph (spec section 4). The top of the value
/// axis is fixed, follows another sensor (memory used up to installed memory) or scales to the data.
/// </summary>
public sealed partial class GraphPanelViewModel : ObservableObject
{
    private readonly PageFormatter _formatter;
    private readonly double _fixedMaximum;

    /// <param name="title">Header text; shown upper-case.</param>
    /// <param name="sensor">The sensor to draw, or null for an empty graph with a dash.</param>
    /// <param name="color">Metric colour of the device.</param>
    /// <param name="context">The page's shared time state.</param>
    /// <param name="formatter">The page's formatter.</param>
    /// <param name="maximum">Fixed top of the value axis; NaN scales to the data.</param>
    /// <param name="maximumSensor">A sensor whose value is the top of the axis while available (installed memory).</param>
    public GraphPanelViewModel(string title, SensorDescriptor? sensor, Color color, GraphContext context,
        PageFormatter formatter, double maximum = double.NaN, SensorDescriptor? maximumSensor = null)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(formatter);
        Title = title.ToUpperInvariant();
        Sensor = sensor;
        Color = color;
        Context = context;
        _formatter = formatter;
        _fixedMaximum = maximum;
        MaximumSensor = maximumSensor;
        Maximum = maximum;
        if (sensor is not null)
        {
            ValueFormat = formatter.ForSensor(sensor);
            AxisFormat = formatter.ForAxis(sensor);
            ScaleCeiling = formatter.ForScale(sensor);
        }
    }

    public string Title { get; }

    public SensorDescriptor? Sensor { get; }

    /// <summary>The id the graph loads its history for.</summary>
    public SensorId? GraphSensor => Sensor?.Id;

    public SensorDescriptor? MaximumSensor { get; }

    public Color Color { get; }

    public GraphContext Context { get; }

    /// <summary>Bottom of the value axis: always zero (rates, loads, temperatures and power start there).</summary>
    public double Minimum { get; }

    public Func<double, string>? ValueFormat { get; }

    public Func<double, string>? AxisFormat { get; }

    /// <summary>Top of the auto-scaled axis for a peak, round in the displayed unit.</summary>
    public Func<double, double>? ScaleCeiling { get; }

    [ObservableProperty]
    public partial double Maximum { get; private set; }

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string Unit { get; private set; } = "";

    public void Update(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var value = _formatter.Format(Sensor is null ? SensorValue.Unavailable : snapshot[Sensor], Sensor);
        Value = value.Number;
        Unit = value.Unit;
        if (MaximumSensor is not null)
        {
            // Only a real, positive limit replaces the fixed one; NaN keeps the axis scaling to the data.
            Maximum = snapshot[MaximumSensor].TryGet(out var top) && top > 0 ? top : _fixedMaximum;
        }
    }
}
