using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// One sensor in a table (Hardware sensor tree, "More sensors", Power lists): its live value, the session minimum and
/// maximum seen since the row was created, its descriptor facts, and, for on-demand sensors, a switch that requests
/// it through the page's <see cref="SensorRequests"/>.
/// </summary>
public sealed partial class SensorRowViewModel : ObservableObject
{
    /// <summary>Indentation per tree level, in pixels (4 px grid).</summary>
    public const double IndentStep = 16;

    private readonly SensorRequests? _requests;
    private double _minimum = double.NaN;
    private double _maximum = double.NaN;

    public SensorRowViewModel(SensorDescriptor sensor, string componentName, SensorRequests? requests = null,
        int depth = 0)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(componentName);
        Sensor = sensor;
        ComponentName = componentName;
        _requests = requests;
        Depth = depth;
        IsRequested = requests?.Contains(sensor.Id) ?? false;
    }

    public SensorDescriptor Sensor { get; }

    public string Id => Sensor.Id.Value;

    public string Name => Sensor.Name;

    /// <summary>Name of the component the sensor belongs to.</summary>
    public string ComponentName { get; }

    public string Provider => Sensor.Provider;

    /// <summary>The well-known role, or empty for platform-specific sensors.</summary>
    public string RoleText => Sensor.Role == SensorRole.None ? "" : Sensor.Role.ToString();

    public string CostText => Sensor.Cost switch
    {
        SensorCost.Low => "low",
        SensorCost.Medium => "medium",
        _ => "on demand",
    };

    /// <summary>Sampled only while requested.</summary>
    public bool IsOnDemand => Sensor.Cost == SensorCost.High;

    /// <summary>The row offers a switch for its on-demand sensor.</summary>
    public bool CanRequest => IsOnDemand && _requests is not null;

    public int Depth { get; }

    public Thickness Indent => new(Depth * IndentStep, 0, 0, 0);

    /// <summary>Smallest value seen, NaN before the first available one.</summary>
    public double Minimum => _minimum;

    /// <summary>Largest value seen, NaN before the first available one.</summary>
    public double Maximum => _maximum;

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string MinimumText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string MaximumText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Two-way: switching it on requests the sensor, switching it off releases the request.</summary>
    [ObservableProperty]
    public partial bool IsRequested { get; set; }

    /// <summary>Folds a new value into the minimum and maximum. Cheap: no text is built.</summary>
    public void Track(SensorValue value)
    {
        if (!value.TryGet(out var v))
        {
            return;
        }

        if (double.IsNaN(_minimum) || v < _minimum)
        {
            _minimum = v;
        }

        if (double.IsNaN(_maximum) || v > _maximum)
        {
            _maximum = v;
        }
    }

    /// <summary>Continues the minimum and maximum of the same sensor's row from an older catalog.</summary>
    public void TakeRange(SensorRowViewModel previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        _minimum = previous._minimum;
        _maximum = previous._maximum;
    }

    /// <summary>Updates the displayed texts.</summary>
    public void Refresh(SensorValue value, PageFormatter formatter, bool range = false)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        Value = formatter.Format(value, Sensor).ToString();
        if (range)
        {
            MinimumText = formatter.Format(new SensorValue(_minimum), Sensor).ToString();
            MaximumText = formatter.Format(new SensorValue(_maximum), Sensor).ToString();
        }
    }

    partial void OnIsRequestedChanged(bool value) => _requests?.Set(Sensor.Id, value);
}
