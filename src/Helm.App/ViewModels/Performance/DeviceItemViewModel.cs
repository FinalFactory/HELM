using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Performance;

/// <summary>The device classes of the Performance page (spec section 7: one page per device).</summary>
public enum DeviceKind
{
    Cpu,
    Memory,
    Gpu,
    Disk,
    Network,
}

/// <summary>
/// One entry of the Performance page's device list: kind label with colour dot, name, headline value, a sub-line and a
/// last-minute sparkline, like a vitals tile. The sensors are found by role inside the device's
/// <see cref="DeviceScope"/>, so every platform fills it the same way; a missing one shows a dash.
/// </summary>
public sealed partial class DeviceItemViewModel : ObservableObject
{
    private const string Separator = " · ";

    private readonly SensorDescriptor? _primary;
    private readonly SensorDescriptor? _secondary;
    private readonly SensorDescriptor? _subFirst;
    private readonly SensorDescriptor? _subSecond;

    public DeviceItemViewModel(DeviceKind kind, string label, DeviceScope scope, Color color, GraphContext context)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(context);
        Kind = kind;
        Label = label.ToUpperInvariant();
        Scope = scope;
        Component = scope.Root;
        Name = scope.Component?.Name ?? scope.Root.Value;
        Color = color;
        Brush = MetricPalette.Brush(color);
        Context = context;

        switch (kind)
        {
            case DeviceKind.Cpu:
                _primary = scope.Find(SensorRole.CpuTotalUtilization);
                _subFirst = scope.Find(SensorRole.CpuAverageClock);
                _subSecond = scope.Find(SensorRole.CpuPackageTemperature);
                SparkMaximum = 100;
                break;
            case DeviceKind.Memory:
                _primary = scope.Find(SensorRole.MemoryUsed);
                _subSecond = scope.Find(SensorRole.MemoryTotal);
                SparkMinimum = double.NaN;
                break;
            case DeviceKind.Gpu:
                _primary = DeviceDetailFactory.GpuMain(scope);
                _subFirst = scope.Find(SensorRole.GpuMemoryUsed);
                _subSecond = scope.Find(SensorRole.GpuMemoryTotal);
                SparkMaximum = 100;
                break;
            case DeviceKind.Disk:
                _primary = scope.Find(SensorRole.DiskReadRate);
                _secondary = scope.Find(SensorRole.DiskWriteRate);
                break;
            case DeviceKind.Network:
                _primary = scope.Find(SensorRole.NetworkReceiveRate);
                _subFirst = scope.Find(SensorRole.NetworkSendRate);
                break;
        }

        SparkSensor = _primary?.Id;
        SparkSecondarySensor = _secondary?.Id;
    }

    public DeviceKind Kind { get; }

    /// <summary>Upper-case micro label ("CPU", "GPU 1", "DISK 0").</summary>
    public string Label { get; }

    public DeviceScope Scope { get; }

    public ComponentId Component { get; }

    public string Name { get; }

    public Color Color { get; }

    public IBrush Brush { get; }

    public GraphContext Context { get; }

    public SensorId? SparkSensor { get; }

    /// <summary>Added to <see cref="SparkSensor"/> (disk read + write).</summary>
    public SensorId? SparkSecondarySensor { get; }

    public double SparkMinimum { get; }

    /// <summary>Fixed top of the sparkline, NaN to fit the data.</summary>
    public double SparkMaximum { get; } = double.NaN;

    [ObservableProperty]
    public partial string Value { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string Unit { get; private set; } = "";

    [ObservableProperty]
    public partial string Sub { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public void Update(SensorSnapshot snapshot, PageFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(formatter);
        var primary = Read(snapshot, _primary);
        FormattedValue headline;
        switch (Kind)
        {
            case DeviceKind.Disk:
            {
                // The headline is read + write; unknown if either is unknown.
                var write = Read(snapshot, _secondary);
                var total = primary.IsAvailable && write.IsAvailable
                    ? new SensorValue(primary.Raw + write.Raw)
                    : SensorValue.Unavailable;
                headline = formatter.Current.Format(total, SensorUnit.BytePerSecond);
                Sub = ValueFormatter.FormatPair("read ", formatter.Format(primary, _primary), Separator, "write ",
                    formatter.Format(write, _secondary));
                break;
            }

            case DeviceKind.Memory:
            {
                headline = formatter.Format(primary, _primary);
                var total = Read(snapshot, _subSecond);
                Sub = total.IsAvailable
                    ? formatter.Current.FormatShare(primary, total) + " of " + formatter.Format(total, _subSecond)
                    : SensorFormatter.NotAvailable;
                break;
            }

            case DeviceKind.Gpu:
                headline = formatter.Format(primary, _primary);
                Sub = ValueFormatter.FormatPair("", formatter.Format(Read(snapshot, _subFirst), _subFirst), " / ", "",
                    formatter.Format(Read(snapshot, _subSecond), _subSecond)) + " VRAM";
                break;
            case DeviceKind.Network:
                headline = formatter.Format(primary, _primary);
                Sub = "↑ " + formatter.Format(Read(snapshot, _subFirst), _subFirst) + " up";
                break;
            default:
                headline = formatter.Format(primary, _primary);
                Sub = formatter.Format(Read(snapshot, _subFirst), _subFirst) + Separator +
                    formatter.Format(Read(snapshot, _subSecond), _subSecond);
                break;
        }

        Value = headline.Number;
        Unit = headline.Unit;
    }

    private static SensorValue Read(SensorSnapshot snapshot, SensorDescriptor? sensor) =>
        sensor is null ? SensorValue.Unavailable : snapshot[sensor];
}
