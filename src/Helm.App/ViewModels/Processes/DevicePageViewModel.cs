using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.Palette;
using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Processes;

/// <summary>
/// Shared behaviour of the device pages (Network, Storage): one shared time axis and cursor with a Log / Linear
/// toggle, coalesced updates on the UI thread only while the page is visible, a rebuild of the device rows only when
/// the sensor catalog changed (hotplug), on-demand sensors requested while visible, and display settings applied
/// live. Devices and sensors are read generically from the catalog (components, kinds, roles), so platform-specific
/// sensors appear without special cases.
/// </summary>
public abstract partial class DevicePageViewModel : PageViewModel, ITimeAxisMode
{
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _settings;
    private readonly SensorRequests _requests;
    private DisplaySettings _display;
    private int _catalogVersion = -1;
    private bool _active;

    protected DevicePageViewModel(string key, string title, IHelmSession session, Action<Action>? post)
        : base(key, title)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
        _display = session.Settings.Display;
        Formatter = ValueFormatter.From(_display);
        Palette = new MetricPalette(_display);
        IsLogarithmic = _display.LogarithmicTimeByDefault;
        Axis = TimeAxis.FromSettings(_display, IsLogarithmic);
        History = session.History;
        _requests = new SensorRequests(session);

        _samples = new UiCoalescer(OnSample, post);
        _settings = new UiCoalescer(OnSettingsChanged, post);
        session.SampleArrived += _samples.Request;
        session.SettingsChanged += _settings.Request;
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    public IHistoryReader History { get; }

    /// <summary>The cursor shared by all graphs on this page.</summary>
    public GraphCursor Cursor { get; } = new();

    [ObservableProperty]
    public partial MetricPalette Palette { get; private set; }

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    [ObservableProperty]
    public partial bool IsLogarithmic { get; set; }

    [ObservableProperty]
    public partial TimeAxis Axis { get; private set; }

    /// <summary>How many times values were refreshed; tests use it to prove coalescing and idleness when hidden.</summary>
    public int UpdateCount { get; private set; }

    /// <summary>On-demand sensors this page keeps sampled while visible.</summary>
    public int RequestedSensorCount => _requests.Count;

    protected IHelmSession Session { get; }

    protected ValueFormatter Formatter { get; private set; }

    public override void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            Refresh();
        }
        else
        {
            _requests.Set([]);
        }
    }

    /// <summary>The sensors the page shows; the high-cost ones among them are requested while it is visible.</summary>
    protected abstract IEnumerable<SensorDescriptor> ShownSensors();

    /// <summary>Recreates the device rows for a new catalog (first update, hotplug, settings change).</summary>
    protected abstract void Rebuild(SensorCatalog catalog);

    /// <summary>Writes the latest values into the rows. Runs once per sample while visible.</summary>
    protected abstract void Update(SensorSnapshot snapshot);

    /// <summary>Reads the session now: rebuilds rows when the catalog changed, then updates values.</summary>
    protected void Refresh()
    {
        UpdateCount++;
        var snapshot = Session.Latest;
        if (snapshot.Catalog.Version != _catalogVersion)
        {
            _catalogVersion = snapshot.Catalog.Version;
            Rebuild(snapshot.Catalog);
        }

        if (_active)
        {
            _requests.Set(ShownSensors());
        }

        if (snapshot.Sequence > 0)
        {
            Now = snapshot.Time;
        }

        Update(snapshot);
    }

    [RelayCommand]
    private void SetLogarithmic() => IsLogarithmic = true;

    [RelayCommand]
    private void SetLinear() => IsLogarithmic = false;

    partial void OnIsLogarithmicChanged(bool value) => Axis = TimeAxis.FromSettings(_display, value);

    private void OnSample()
    {
        // A hidden page does no work; SetActive(true) reads the latest state.
        if (_active)
        {
            Refresh();
        }
    }

    private void OnSettingsChanged()
    {
        _display = Session.Settings.Display;
        Formatter = ValueFormatter.From(_display);
        Palette = new MetricPalette(_display);
        Axis = TimeAxis.FromSettings(_display, IsLogarithmic);
        // Rows carry colours and formatted text: rebuild them.
        _catalogVersion = -1;
        Refresh();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Session.SampleArrived -= _samples.Request;
            Session.SettingsChanged -= _settings.Request;
            _requests.Set([]);
        }

        base.Dispose(disposing);
    }
}
