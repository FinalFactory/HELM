using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.ViewModels.Palette;
using Helm.App.ViewModels.Performance;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>
/// The Performance page (spec section 7: one page per device). Left, the devices from the catalog (CPU, memory, each
/// GPU, disk and network interface) with headline value and sparkline; right, the selected device's detail. While the
/// page is visible it follows every sample (coalesced on the UI thread) and requests the selected device's on-demand
/// sensors; while hidden it does no work and holds no requests.
/// </summary>
public sealed partial class PerformancePageViewModel : PageViewModel, ITimeAxisMode
{
    private readonly IHelmSession _session;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _settings;
    private readonly SensorRequests _requests;
    private readonly PageFormatter _formatter;
    private MetricPalette _palette;
    private SensorCatalog? _catalog;
    private bool _active;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    public PerformancePageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("performance", "Performance")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        var display = session.Settings.Display;
        _formatter = new PageFormatter(ValueFormatter.From(display));
        _palette = new MetricPalette(display);
        Context = new GraphContext(session.History, display);
        _requests = new SensorRequests(session);
        _samples = new UiCoalescer(Update, post);
        _settings = new UiCoalescer(ApplySettings, post);
        session.SampleArrived += _samples.Request;
        session.SettingsChanged += _settings.Request;
        Update();
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    public GraphContext Context { get; }

    /// <summary>The page's Log | Linear toggle (all its graphs share <see cref="Context"/>).</summary>
    public bool IsLogarithmic
    {
        get => Context.IsLogarithmic;
        set => Context.IsLogarithmic = value;
    }

    /// <summary>The on-demand sensors this page wants (those of the selected device).</summary>
    public SensorRequests Requests => _requests;

    /// <summary>How many times values were refreshed; tests use it to prove coalescing and idling.</summary>
    public int UpdateCount { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<DeviceItemViewModel> Devices { get; private set; } = [];

    [ObservableProperty]
    public partial DeviceItemViewModel? SelectedDevice { get; set; }

    [ObservableProperty]
    public partial DeviceDetailViewModel? Detail { get; private set; }

    /// <summary>Shown when the catalog has no device at all (before the first sample, or an empty platform).</summary>
    public bool IsEmpty => Devices.Count == 0;

    public string EmptyText { get; } = "No devices yet. HELM lists the CPU, memory, GPUs, disks and network " +
        "interfaces as soon as the collector has discovered them.";

    public override void SetActive(bool active)
    {
        _active = active;
        _requests.SetActive(active);
        if (active)
        {
            // Hidden pages skip samples; catch up at once instead of showing stale values until the next one.
            Update();
        }
    }

    /// <summary>Selects the device on <paramref name="component"/>; unknown ids are ignored.</summary>
    public void Select(ComponentId component)
    {
        var device = Devices.FirstOrDefault(d => d.Component == component);
        if (device is not null)
        {
            SelectedDevice = device;
        }
    }

    partial void OnSelectedDeviceChanged(DeviceItemViewModel? value)
    {
        foreach (var device in Devices)
        {
            device.IsSelected = ReferenceEquals(device, value);
        }

        Detail = value is null
            ? null
            : DeviceDetailFactory.CreateDetail(value, _catalog ?? _session.Latest.Catalog, _formatter);
        _requests.SetAll(Detail?.OnDemand ?? []);
        Detail?.Update(_session.Latest);
    }

    partial void OnDevicesChanged(IReadOnlyList<DeviceItemViewModel> value) => OnPropertyChanged(nameof(IsEmpty));

    private void ApplySettings()
    {
        var display = _session.Settings.Display;
        _formatter.Current = ValueFormatter.From(display);
        _palette = new MetricPalette(display);
        Context.ApplyDisplay(display);
        // Colours live on the device view models: rebuild them, keeping the selection.
        _catalog = null;
        Update();
    }

    private void Update()
    {
        // A hidden page does nothing per sample (the first call from the constructor fills it once).
        if (!_active && _catalog is not null)
        {
            return;
        }

        UpdateCount++;
        var snapshot = _session.Latest;
        if (!ReferenceEquals(snapshot.Catalog, _catalog))
        {
            Rebuild(snapshot.Catalog);
        }

        if (snapshot.Sequence > 0)
        {
            Context.Now = snapshot.Time;
        }

        foreach (var device in Devices)
        {
            device.Update(snapshot, _formatter);
        }

        Detail?.Update(snapshot);
    }

    private void Rebuild(SensorCatalog catalog)
    {
        _catalog = catalog;
        var selected = SelectedDevice?.Component;
        Devices = DeviceDetailFactory.CreateDevices(catalog, _palette, Context);
        // A new instance even for the same component, so the detail is rebuilt: the new catalog may have other sensors.
        SelectedDevice = Devices.FirstOrDefault(d => d.Component == selected) ?? (Devices.Count > 0 ? Devices[0] : null);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.SampleArrived -= _samples.Request;
            _session.SettingsChanged -= _settings.Request;
            _requests.Dispose();
        }

        base.Dispose(disposing);
    }
}
