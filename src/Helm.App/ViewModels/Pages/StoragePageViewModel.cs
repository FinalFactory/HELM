using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.ViewModels.Processes;
using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>One disk: name, model, capacity, read and write rates, active time, temperature and an I/O sparkline.</summary>
public sealed partial class DiskViewModel : ObservableObject
{
    /// <summary>Drive temperature from which the value is shown in the warning colour.</summary>
    internal const double HotCelsius = 70;

    private readonly SensorDescriptor? _read;
    private readonly SensorDescriptor? _write;
    private readonly SensorDescriptor? _active;
    private readonly SensorDescriptor? _temperature;
    private readonly SensorDescriptor[] _others;

    internal DiskViewModel(HardwareComponent component, SensorCatalog catalog, IHistoryReader history, Color color,
        ValueFormatter formatter)
    {
        Id = component.Id;
        Name = component.Name;
        var model = component.GetProperty(ComponentProperties.Model);
        ModelText = string.IsNullOrWhiteSpace(model) ? SensorFormatter.NotAvailable : model.Trim();
        CapacityText = component.TryGetUInt64(ComponentProperties.CapacityBytes, out var capacity) && capacity > 0
            ? formatter.Format(capacity, SensorUnit.Byte).ToString()
            : SensorFormatter.NotAvailable;
        History = history;
        Color = color;
        _read = catalog.FindFirst(component.Id, SensorRole.DiskReadRate);
        _write = catalog.FindFirst(component.Id, SensorRole.DiskWriteRate);
        _active = catalog.FindFirst(component.Id, SensorRole.DiskActiveTime);
        _temperature = catalog.FindFirst(component.Id, SensorRole.DiskTemperature);
        _others = SensorPageSupport.Others(catalog, component.Id, _read, _write, _active, _temperature);
        ReadSensor = _read?.Id;
        WriteSensor = _write?.Id;
    }

    public ComponentId Id { get; }

    public string Name { get; }

    public string ModelText { get; }

    public string CapacityText { get; }

    public IHistoryReader History { get; }

    public Color Color { get; }

    public SensorId? ReadSensor { get; }

    /// <summary>Added to <see cref="ReadSensor"/> in the sparkline (total I/O).</summary>
    public SensorId? WriteSensor { get; }

    [ObservableProperty]
    public partial string ReadText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string WriteText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string ActiveText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Active time 0–1 for the inline bar.</summary>
    [ObservableProperty]
    public partial double ActiveFraction { get; private set; }

    [ObservableProperty]
    public partial string TemperatureText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial bool IsHot { get; private set; }

    /// <summary>Other sensors of the disk (operations, platform extras), as one line.</summary>
    [ObservableProperty]
    public partial string ExtraText { get; private set; } = "";

    /// <summary>The sub-line under the name: the model when it adds something, then the extras.</summary>
    [ObservableProperty]
    public partial string DetailText { get; private set; } = "";

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    internal IEnumerable<SensorDescriptor> Sensors =>
        new[] { _read, _write, _active, _temperature }.OfType<SensorDescriptor>().Concat(_others);

    internal void Update(SensorSnapshot snapshot, ValueFormatter formatter, DateTimeOffset now)
    {
        ReadText = formatter.Format(SensorPageSupport.Value(snapshot, _read), SensorUnit.BytePerSecond).ToString();
        WriteText = formatter.Format(SensorPageSupport.Value(snapshot, _write), SensorUnit.BytePerSecond).ToString();
        var active = SensorPageSupport.Value(snapshot, _active);
        ActiveText = formatter.Format(active, SensorUnit.Percent).ToString();
        ActiveFraction = active.TryGet(out var percent) ? Math.Clamp(percent / 100, 0, 1) : 0;
        var temperature = SensorPageSupport.Value(snapshot, _temperature);
        TemperatureText = formatter.Format(temperature, SensorUnit.Celsius).ToString();
        IsHot = temperature.TryGet(out var celsius) && celsius >= HotCelsius;
        ExtraText = SensorPageSupport.FormatLine(snapshot, _others, formatter);
        DetailText = SensorPageSupport.Join(ModelText == Name || ModelText == SensorFormatter.NotAvailable
            ? ""
            : ModelText, ExtraText);
        Now = now;
    }
}

/// <summary>
/// The Storage page: total read and write on the shared time axis, one row per disk (components of kind
/// <see cref="ComponentKind.Disk"/> under <see cref="ComponentIds.Storage"/>), and extra sensors a platform puts on
/// the storage component (Linux PSI I/O pressure) as tiles.
/// </summary>
public sealed partial class StoragePageViewModel : DevicePageViewModel
{
    private SensorDescriptor? _read;
    private SensorDescriptor? _write;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the Avalonia dispatcher.</param>
    public StoragePageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("storage", "Storage", session, post)
    {
        FormatRate = value => Formatter.Format(value, SensorUnit.BytePerSecond).ToString();
        Refresh();
    }

    [ObservableProperty]
    public partial IReadOnlyList<DiskViewModel> Disks { get; private set; } = [];

    [ObservableProperty]
    public partial string DiskCountText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Whether any disk reports a temperature (otherwise the column is hidden).</summary>
    [ObservableProperty]
    public partial bool HasTemperatures { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<SensorTileViewModel> Extras { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasExtras { get; private set; }

    /// <summary>"I/O PRESSURE" when the extras are pressure sensors (Linux PSI), else a generic title.</summary>
    [ObservableProperty]
    public partial string ExtrasTitle { get; private set; } = "";

    [ObservableProperty]
    public partial SensorId? ReadSensor { get; private set; }

    [ObservableProperty]
    public partial SensorId? WriteSensor { get; private set; }

    [ObservableProperty]
    public partial string ReadValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string ReadUnit { get; private set; } = "";

    [ObservableProperty]
    public partial string WriteValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string WriteUnit { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string EmptyText { get; private set; } = "";

    public bool IsEmpty => EmptyText.Length > 0;

    public Color DiskColor => Palette.Disk;

    public Func<double, string> FormatRate { get; }

    protected override IEnumerable<SensorDescriptor> ShownSensors() =>
        new[] { _read, _write }.OfType<SensorDescriptor>()
            .Concat(Disks.SelectMany(static d => d.Sensors))
            .Concat(Extras.Select(static e => e.Descriptor));

    protected override void Rebuild(SensorCatalog catalog)
    {
        _read = catalog.FindFirst(ComponentIds.Storage, SensorRole.DiskTotalReadRate) ??
            catalog.FindFirst(SensorRole.DiskTotalReadRate);
        _write = catalog.FindFirst(ComponentIds.Storage, SensorRole.DiskTotalWriteRate) ??
            catalog.FindFirst(SensorRole.DiskTotalWriteRate);
        ReadSensor = _read?.Id;
        WriteSensor = _write?.Id;
        OnPropertyChanged(nameof(DiskColor));

        var disks = new List<DiskViewModel>();
        foreach (var component in catalog.GetChildren(ComponentIds.Storage))
        {
            if (component.Kind == ComponentKind.Disk)
            {
                disks.Add(new DiskViewModel(component, catalog, History, Palette.Disk, Formatter));
            }
        }

        Disks = disks;
        DiskCountText = SensorPageSupport.IsCollecting(catalog) ? SensorFormatter.NotAvailable
            : ValueFormatter.FormatCount(disks.Count);
        HasTemperatures = disks.Exists(d => d.Sensors.Any(static s => s.Role == SensorRole.DiskTemperature));

        var extras = SensorPageSupport.Others(catalog, ComponentIds.Storage, _read, _write);
        Extras = extras.Select(s => new SensorTileViewModel(s, History, Palette.Disk)).ToArray();
        HasExtras = extras.Length > 0;
        ExtrasTitle = extras.Length > 0 && Array.TrueForAll(extras, static s => s.Kind == SensorKind.Pressure)
            ? "I/O PRESSURE"
            : "STORAGE SENSORS";
        EmptyText = disks.Count > 0
            ? ""
            : SensorPageSupport.IsCollecting(catalog)
                ? SensorPageSupport.Collecting
            : _read is null
                ? "Disk counters are not available on this platform."
                : "This platform reports totals only, no individual disks.";
    }

    protected override void Update(SensorSnapshot snapshot)
    {
        var read = Formatter.Format(SensorPageSupport.Value(snapshot, _read), SensorUnit.BytePerSecond);
        var write = Formatter.Format(SensorPageSupport.Value(snapshot, _write), SensorUnit.BytePerSecond);
        ReadValue = read.Number;
        ReadUnit = read.Unit;
        WriteValue = write.Number;
        WriteUnit = write.Unit;
        foreach (var disk in Disks)
        {
            disk.Update(snapshot, Formatter, Now);
        }

        foreach (var tile in Extras)
        {
            tile.Update(snapshot, Formatter, Now);
        }
    }
}
