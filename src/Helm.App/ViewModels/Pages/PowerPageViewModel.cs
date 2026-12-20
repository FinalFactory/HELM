using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.ViewModels.Palette;
using Helm.App.ViewModels.Performance;
using SensorPageSupport = Helm.App.ViewModels.Processes.SensorPageSupport;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>
/// The Power page: batteries and UPS units (by role), the measured power draw of CPU packages and GPUs with a total that
/// is labelled as partial, CPU clock and package power on the shared time axis, every other power and energy sensor,
/// with on-demand sensors switchable. Without a battery or power sensors it explains why instead of staying empty.
/// </summary>
public sealed partial class PowerPageViewModel : PageViewModel, ITimeAxisMode
{
    /// <summary>Modules that provide batteries and UPS units (Windows, Linux, macOS).</summary>
    private static readonly string[] BatteryModules = ["windows.battery", "linux.power", "macos.battery"];

    /// <summary>Modules that provide CPU package or GPU board power.</summary>
    private static readonly string[] PowerModules = ["windows.emi", "nvml", "linux.hwmon", "linux.drm"];

    private const string DetectedTitle = "No battery or UPS detected";
    private const string SwitchedOffTitle = "Battery module switched off";

    private readonly IHelmSession _session;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _settings;
    private readonly SensorRequests _requests;
    private readonly PageFormatter _formatter;
    private MetricPalette _palette;
    private readonly string _machineBatteryText;
    private readonly string _sourcesText;
    private SensorCatalog? _catalog;
    private bool _active;
    private bool _collecting;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    public PowerPageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("power", "Power")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        var display = session.Settings.Display;
        _formatter = new PageFormatter(ValueFormatter.From(display));
        _palette = new MetricPalette(display);
        Context = new GraphContext(session.History, display);
        _requests = new SensorRequests(session);
        _machineBatteryText = session.PlatformName switch
        {
            "windows" => "HELM shows charge, power and time remaining for every battery and UPS that Windows " +
                "reports through its battery driver. This machine reports none.",
            "macos" => "HELM shows charge, power and time remaining for the battery macOS reports " +
                "(AppleSmartBattery). This machine reports none.",
            _ => "HELM shows charge, power and time remaining for every battery and UPS the kernel lists under " +
                "/sys/class/power_supply. This machine lists none.",
        };
        _sourcesText = session.PlatformName switch
        {
            "windows" => "CPU package power comes from the Energy Meter Interface (most recent AMD and Intel " +
                "processors, no driver needed), GPU board power from NVIDIA's NVML.",
            "macos" => "Power readings on macOS need SMC access, which HELM does not read yet.",
            _ => "CPU and board power come from hwmon (for example amd_energy, zenpower or RAPL), GPU power from NVML " +
                "or amdgpu.",
        };
        UpdateModuleNotes();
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

    public SensorRequests Requests => _requests;

    public int UpdateCount { get; private set; }

    /// <summary>"No battery or UPS detected", or that the battery module is switched off (then nothing was looked for).</summary>
    [ObservableProperty]
    public partial string NoBatteryTitle { get; private set; } = DetectedTitle;

    [ObservableProperty]
    public partial string NoBatteryText { get; private set; } = "";

    /// <summary>The whole page has no power reading at all: why (no sensors, or modules switched off).</summary>
    [ObservableProperty]
    public partial string NoPowerText { get; private set; } = "";

    /// <summary>The measured-draw panel has no CPU package or GPU power to add up: why.</summary>
    [ObservableProperty]
    public partial string NoSourcesText { get; private set; } = "";

    /// <summary>Label of the total: it adds only what is measured, never an estimate of the whole machine.</summary>
    public string TotalLabel { get; } = "MEASURED DRAW · PARTIAL";

    [ObservableProperty]
    public partial IReadOnlyList<BatteryViewModel> Batteries { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasBattery { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<PowerSourceViewModel> Sources { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasSources { get; private set; }

    [ObservableProperty]
    public partial string TotalValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string TotalUnit { get; private set; } = "";

    /// <summary>What the total covers ("measured components only · CPU package + 2 GPUs").</summary>
    [ObservableProperty]
    public partial string TotalNote { get; private set; } = "";

    [ObservableProperty]
    public partial GraphPanelViewModel? CpuPower { get; private set; }

    [ObservableProperty]
    public partial GraphPanelViewModel? CpuClock { get; private set; }

    [ObservableProperty]
    public partial bool HasCpuGraphs { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<GraphPanelViewModel> GpuPower { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasGpuPower { get; private set; }

    /// <summary>Two GPU graphs per row; a single one takes the full width.</summary>
    [ObservableProperty]
    public partial int GpuColumns { get; private set; } = 2;

    /// <summary>Power sensors that are not part of the total (per-core, platform-specific, on demand).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SensorRowViewModel> OtherPower { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasOtherPower { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<SensorRowViewModel> Energy { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasEnergy { get; private set; }

    /// <summary>The machine reports no power reading at all (no battery, no power or energy sensor).</summary>
    [ObservableProperty]
    public partial bool HasNoPowerSensors { get; private set; }

    public override void SetActive(bool active)
    {
        _active = active;
        _requests.SetActive(active);
        if (active)
        {
            UpdateModuleNotes();
            Update();
        }
    }

    /// <summary>
    /// The empty-state texts. A missing battery or power sensor is only stated as a fact of the machine when the
    /// modules that would read it are on; a module switched off in Settings → Modules is named instead (honest data:
    /// HELM did not look). Runs at start, when shown, and after settings or modules changed.
    /// </summary>
    private void UpdateModuleNotes()
    {
        if (_collecting)
        {
            // No sample yet: nothing is known about batteries or power sensors, so nothing is claimed.
            NoBatteryTitle = "Battery";
            NoBatteryText = SensorPageSupport.Collecting;
            NoPowerText = SensorPageSupport.Collecting;
            NoSourcesText = SensorPageSupport.Collecting;
            return;
        }

        var modules = _session.Modules;
        var batteryOff = SwitchedOff(modules, BatteryModules);
        var powerOff = SwitchedOff(modules, PowerModules);
        NoBatteryTitle = batteryOff.Count > 0 ? SwitchedOffTitle : DetectedTitle;
        NoBatteryText = batteryOff.Count > 0
            ? $"The {string.Join(", ", batteryOff)} module is switched off (Settings → Modules), so HELM does not read " +
                "batteries or UPS units."
            : _machineBatteryText;
        var anyOff = batteryOff.Concat(powerOff).ToList();
        NoPowerText = anyOff.Count > 0
            ? "Switched off in Settings → Modules: " + string.Join(", ", OrderedAsModules(modules, anyOff)) + ". " +
                _sourcesText
            : "No power sensors on this machine. " + _sourcesText;
        NoSourcesText = powerOff.Count > 0
            ? "Switched off in Settings → Modules: " + string.Join(", ", powerOff) + ". " + _sourcesText
            : "Nothing to add up: no CPU package or GPU board power sensor. " + _sourcesText;
    }

    /// <summary>Names of the modules among <paramref name="ids"/> that exist here and are switched off, in module order.</summary>
    private static List<string> SwitchedOff(IReadOnlyList<ModuleState> modules, string[] ids) =>
        [.. modules.Where(m => !m.Enabled && ids.Contains(m.Info.Id, StringComparer.Ordinal)).Select(static m => m.Info.Name)];

    private static IEnumerable<string> OrderedAsModules(IReadOnlyList<ModuleState> modules, List<string> names) =>
        modules.Select(static m => m.Info.Name).Where(names.Contains);

    private void ApplySettings()
    {
        UpdateModuleNotes();
        var display = _session.Settings.Display;
        _formatter.Current = ValueFormatter.From(display);
        _palette = new MetricPalette(display);
        Context.ApplyDisplay(display);
        _catalog = null;
        Update();
    }

    private void Update()
    {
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

        foreach (var battery in Batteries)
        {
            battery.Update(snapshot);
        }

        UpdateTotal(snapshot);
        CpuPower?.Update(snapshot);
        CpuClock?.Update(snapshot);
        foreach (var graph in GpuPower)
        {
            graph.Update(snapshot);
        }

        foreach (var row in OtherPower)
        {
            row.Refresh(snapshot[row.Sensor], _formatter);
        }

        foreach (var row in Energy)
        {
            row.Refresh(snapshot[row.Sensor], _formatter);
        }
    }

    private void UpdateTotal(SensorSnapshot snapshot)
    {
        double total = 0;
        var available = 0;
        Span<double> watts = Sources.Count <= 64 ? stackalloc double[Sources.Count] : new double[Sources.Count];
        for (var i = 0; i < Sources.Count; i++)
        {
            watts[i] = Sources[i].Update(snapshot, _formatter);
            if (!double.IsNaN(watts[i]))
            {
                total += watts[i];
                available++;
            }
        }

        for (var i = 0; i < Sources.Count; i++)
        {
            Sources[i].SetShare(watts[i], total);
        }

        // No part with a value: a dash, never "0 W".
        var formatted = _formatter.Current.Format(available > 0 ? new SensorValue(total) : SensorValue.Unavailable,
            SensorUnit.Watt);
        TotalValue = formatted.Number;
        TotalUnit = formatted.Unit;
        var missing = Sources.Count - available;
        TotalNote = Sources.Count == 0 ? "" : "measured components only · " + DescribeParts() +
            (missing > 0 ? " · " + missing.ToString(CultureInfo.InvariantCulture) + " without value" : "");
    }

    private string DescribeParts()
    {
        var cpus = Sources.Count(static s => s.Sensor.Role == SensorRole.CpuPackagePower);
        var gpus = Sources.Count - cpus;
        var parts = new List<string>(2);
        if (cpus > 0)
        {
            parts.Add(cpus == 1 ? "CPU package" : cpus.ToString(CultureInfo.InvariantCulture) + " CPU packages");
        }

        if (gpus > 0)
        {
            parts.Add(gpus == 1 ? "1 GPU" : gpus.ToString(CultureInfo.InvariantCulture) + " GPUs");
        }

        return string.Join(" + ", parts);
    }

    private void Rebuild(SensorCatalog catalog)
    {
        _catalog = catalog;
        if (SensorPageSupport.IsCollecting(catalog) != _collecting)
        {
            _collecting = !_collecting;
            UpdateModuleNotes();
        }

        string NameOf(ComponentId id) => catalog.TryGetComponent(id, out var component) ? component.Name : id.Value;
        bool OnBattery(SensorDescriptor sensor) =>
            catalog.TryGetComponent(sensor.Component, out var component) && component.Kind == ComponentKind.Battery;

        // Batteries: every component that reports a level, power or time remaining under a battery role.
        var batteries = new List<BatteryViewModel>();
        var batteryComponents = catalog.FindAll(SensorRole.BatteryLevel)
            .Concat(catalog.FindAll(SensorRole.BatteryPower))
            .Concat(catalog.FindAll(SensorRole.BatteryTimeRemaining))
            .Select(static s => s.Component)
            .Distinct()
            .ToList();
        foreach (var id in batteryComponents)
        {
            var level = catalog.FindFirst(id, SensorRole.BatteryLevel);
            var power = catalog.FindFirst(id, SensorRole.BatteryPower);
            var time = catalog.FindFirst(id, SensorRole.BatteryTimeRemaining);
            var others = catalog.GetSensors(id)
                .Where(s => s != level && s != power && s != time)
                .Select(s => new SensorRowViewModel(s, NameOf(id), _requests))
                .ToList();
            batteries.Add(new BatteryViewModel(NameOf(id), level, power, time, others, _formatter));
        }

        Batteries = batteries;
        HasBattery = batteries.Count > 0;

        // The total: CPU package and GPU board power, one sensor per component (the sampler keeps a role once each).
        var cpuBrush = MetricPalette.Brush(_palette.Cpu);
        var gpuBrush = MetricPalette.Brush(_palette.Gpu);
        var sources = new List<PowerSourceViewModel>();
        foreach (var sensor in catalog.FindAll(SensorRole.CpuPackagePower))
        {
            sources.Add(new PowerSourceViewModel(PackageLabel(catalog, sensor), sensor, cpuBrush));
        }

        foreach (var sensor in catalog.FindAll(SensorRole.GpuPower))
        {
            sources.Add(new PowerSourceViewModel(NameOf(sensor.Component), sensor, gpuBrush));
        }

        Sources = sources;
        HasSources = sources.Count > 0;

        var cpuPower = catalog.FindFirst(SensorRole.CpuPackagePower);
        var cpuClock = catalog.FindFirst(SensorRole.CpuAverageClock);
        CpuPower = cpuPower is null ? null
            : new GraphPanelViewModel("CPU · Package power", cpuPower, _palette.Cpu, Context, _formatter);
        CpuClock = cpuClock is null ? null
            : new GraphPanelViewModel("CPU · Average clock", cpuClock, _palette.Cpu, Context, _formatter);
        HasCpuGraphs = CpuPower is not null || CpuClock is not null;

        GpuPower = catalog.FindAll(SensorRole.GpuPower)
            .Select(s => new GraphPanelViewModel(NameOf(s.Component) + " · Power", s, _palette.Gpu, Context, _formatter))
            .ToList();
        HasGpuPower = GpuPower.Count > 0;
        GpuColumns = GpuPower.Count == 1 ? 1 : 2;

        var counted = sources.Select(static s => s.Sensor.Id).ToHashSet();
        OtherPower = catalog.Sensors
            .Where(s => s.Kind == SensorKind.Power && !counted.Contains(s.Id) && !OnBattery(s))
            .Select(s => new SensorRowViewModel(s, NameOf(s.Component), _requests))
            .ToList();
        HasOtherPower = OtherPower.Count > 0;
        Energy = catalog.Sensors
            .Where(s => s.Kind == SensorKind.Energy && !OnBattery(s))
            .Select(s => new SensorRowViewModel(s, NameOf(s.Component), _requests))
            .ToList();
        HasEnergy = Energy.Count > 0;
        // Before the first sample nothing is known: the panels say "Collecting …" instead.
        HasNoPowerSensors = !_collecting && !HasBattery && !HasSources && !HasOtherPower && !HasEnergy;
    }

    /// <summary>"CPU package", or "CPU package 1" on multi-socket machines.</summary>
    private static string PackageLabel(SensorCatalog catalog, SensorDescriptor sensor) =>
        catalog.FindAll(SensorRole.CpuPackagePower).Count == 1
            ? "CPU package"
            : "CPU package " + sensor.Component.Value[(sensor.Component.Value.LastIndexOf('/') + 1)..];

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
