using Helm.App.DesignData;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Shell;

/// <summary>
/// A session for settings, palette and alert tests: live values come from <see cref="FakeSession"/>; modules,
/// settings and alerts are scripted and every <see cref="ApplyModules"/> and <see cref="ApplySettings"/> call is
/// recorded. Settings are validated with the real <see cref="SettingsValidator"/>, so error paths are the real ones.
/// </summary>
internal sealed class RecordingSession : IHelmSession
{
    public static readonly ModuleInfo Cpu = new(ModuleInfo.StandardIds.Cpu, "Processor",
        "Utilization, clocks and temperatures of every core.", Cost: "~0.2 MiB");

    public static readonly ModuleInfo Nvml = new("nvml", "NVIDIA GPUs (NVML)",
        "Utilization, memory, power, clocks and fans of NVIDIA GPUs through the driver's NVML library.",
        RequiresRestartToUnload: true, Cost: "~14 MiB memory");

    public static readonly ModuleInfo Sensors = new("windows.sensors", "Hardware monitors",
        "Mainboard temperatures and fans where the platform exposes them.", DefaultEnabled: false);

    private readonly FakeSession _inner;
    private readonly Lock _lock = new();
    private HelmSettings _settings;
    private List<ModuleState> _modules;
    private List<AlertEvent> _alerts = [];
    private readonly List<Incident> _raised = [];
    private ProcessSnapshot _processes;

    /// <param name="time">The clock; a new manual one at <see cref="TestData.Start"/> when null.</param>
    /// <param name="settings">The settings; defaults when null.</param>
    /// <param name="battery">Whether the synthetic machine has a battery.</param>
    /// <param name="modules">Modules on top of the standard three (platform modules such as windows.battery).</param>
    public RecordingSession(ManualTimeProvider? time = null, HelmSettings? settings = null, bool battery = true,
        IEnumerable<ModuleState>? modules = null)
    {
        Time = time ?? new ManualTimeProvider(TestData.Start);
        _inner = new FakeSession(new FakeSessionOptions { Time = Time, Battery = battery });
        _processes = _inner.Processes;
        _inner.ProcessesUpdated += OnInnerProcesses;
        _inner.IncidentRecorded += incident => IncidentRecorded?.Invoke(incident);
        _settings = settings?.Clone() ?? new HelmSettings();
        _modules =
        [
            new ModuleState(Cpu, true, true, false, ["cpu"]),
            new ModuleState(Nvml, true, true, false, ["nvml-gpu", "nvml-power"]),
            new ModuleState(Sensors, false, false, false, []),
            .. modules ?? [],
        ];
    }

    public ManualTimeProvider Time { get; }

    public List<IReadOnlyDictionary<string, bool>> ModuleCalls { get; } = [];

    public List<HelmSettings> SettingsCalls { get; } = [];

    /// <summary>What <see cref="ApplySettings"/> reports as needing a restart.</summary>
    public Func<HelmSettings, IReadOnlyList<string>> RestartRequired { get; set; } = static _ => [];

    /// <summary>Extra validation errors on top of the validator's (to test unmapped messages).</summary>
    public Func<HelmSettings, IReadOnlyList<string>> ExtraErrors { get; set; } = static _ => [];

    public int SampleNowCount { get; private set; }

    public int ResourceUsageCalls { get; private set; }

    public ResourceUsage Usage { get; set; } =
        new(0.07, 21 * 1024 * 1024, 48 * 1024 * 1024, 32 * 1024 * 1024, TimeSpan.FromMilliseconds(0.42));

    public string PlatformName => "windows";

    /// <summary>Blocking in a real in-process session until the platform is up: reading it early is a bug here.</summary>
    public IHostInfo? Host => HasStarted || !StrictReadiness ? _inner.Host : throw new InvalidOperationException(ReadBeforeReady);

    /// <summary>Throw on reads of blocking members before the first sample (startup-path tests).</summary>
    public bool StrictReadiness { get; set; }

    /// <summary>Not ready until the first sample, like an in-process session whose platform is still starting.</summary>
    public bool IsReady => HasStarted;

    private const string ReadBeforeReady = "Read before the session was ready: this blocks the first frame.";

    public CollectorInfo Collector { get; set; } = new(CollectorKind.InProcess, false, "in-process");

    public SensorSnapshot Latest => HasStarted ? _inner.Latest : NotStarted;

    /// <summary>
    /// False: the session was created but its first sample has not come yet (an in-process session starts sampling
    /// after the window shows): no sensors, no values, no processes, no provider statuses, and no events.
    /// </summary>
    public bool HasStarted { get; private set; } = true;

    private static readonly SensorSnapshot NotStarted = new SensorSnapshotStore().Capture();

    /// <summary>A session whose first sample is still to come; <see cref="Start"/> delivers it.</summary>
    public static RecordingSession NotYetStarted()
    {
        var session = new RecordingSession();
        session.HasStarted = false;
        return session;
    }

    /// <summary>The first sample arrives.</summary>
    public void Start()
    {
        HasStarted = true;
        Tick();
    }

    public event Action? SampleArrived
    {
        add => _inner.SampleArrived += value;
        remove => _inner.SampleArrived -= value;
    }

    public IHistoryReader History => _inner.History;

    public ProcessSnapshot Processes => !HasStarted ? ProcessSnapshot.Empty
        : WithoutRates(ProcessesFollowVisibility ? _processes : _inner.Processes);

    /// <summary>Process lists come without CPU shares, like the first list after a session started.</summary>
    public bool ProcessesWithoutRates { get; set; }

    private ProcessSnapshot WithoutRates(ProcessSnapshot snapshot) => !ProcessesWithoutRates ? snapshot
        : new ProcessSnapshot(snapshot.Time, snapshot.Fields,
            [.. snapshot.Processes.Select(static p => p with { CpuPercent = double.NaN })]);

    public event Action? ProcessesUpdated;

    public IProcessHistory ProcessHistory => _inner.ProcessHistory;

    /// <summary>
    /// When set, process lists arrive only while <see cref="ProcessesVisible"/> is on, as a session with per-process
    /// history at its slow background interval looks within a few seconds.
    /// </summary>
    public bool ProcessesFollowVisibility { get; set; }

    public bool ProcessesVisible
    {
        get;
        set
        {
            field = value;
            VisibilityChanges.Add(value);
        }
    }

    /// <summary>Every <see cref="ProcessesVisible"/> assignment, in order.</summary>
    public List<bool> VisibilityChanges { get; } = [];

    private void OnInnerProcesses()
    {
        if (!ProcessesFollowVisibility || ProcessesVisible)
        {
            _processes = _inner.Processes;
            ProcessesUpdated?.Invoke();
        }
    }

    public IProcessControl? ProcessControl => null;

    public IReadOnlyList<string> Diagnostics { get; set; } =
        ["Hardware monitors: off in the settings.", "Per-process I/O needs elevation; shown as a dash."];

    public IReadOnlyList<ModuleState> Modules
    {
        get
        {
            lock (_lock)
            {
                return [.. _modules];
            }
        }
    }

    public HelmSettings Settings
    {
        get
        {
            lock (_lock)
            {
                return _settings.Clone();
            }
        }
    }

    public event Action? SettingsChanged;

    public IReadOnlyList<AlertEvent> Alerts
    {
        get
        {
            lock (_lock)
            {
                return [.. _alerts];
            }
        }
    }

    public event Action<AlertEvent>? AlertChanged;

    /// <summary>Incidents, "that was slow" and the system lists come from the demo session, plus raised ones.</summary>
    public IReadOnlyList<Incident> Incidents
    {
        get
        {
            if (!HasStarted && StrictReadiness)
            {
                throw new InvalidOperationException(ReadBeforeReady);
            }

            lock (_lock)
            {
                return [.. _raised.Concat(_inner.Incidents).OrderByDescending(static i => i.Time)];
            }
        }
    }

    public event Action<Incident>? IncidentRecorded;

    /// <summary>Records an incident as hang detection, pressure or an alert would, and raises the event.</summary>
    public void RaiseIncident(Incident incident)
    {
        lock (_lock)
        {
            _raised.Add(incident);
        }

        IncidentRecorded?.Invoke(incident);
    }

    public int MarkSlowNowCount { get; private set; }

    /// <summary>False makes "that was slow" unsupported (an older collector).</summary>
    public bool SupportsIncidents { get; set; } = true;

    public Incident? MarkSlowNow()
    {
        MarkSlowNowCount++;
        return SupportsIncidents ? _inner.MarkSlowNow() : null;
    }

    /// <summary>When set, the service manager cannot be queried: no list, and this as the reason.</summary>
    public string? ServicesFailure { get; set; }

    public IReadOnlyList<ServiceInfo>? GetServices() => ServicesFailure is null ? _inner.GetServices() : null;

    public string? ServicesUnavailableReason => ServicesFailure;

    public bool CanControlServices => _inner.CanControlServices;

    public bool TryControlService(string name, bool start, out string? failure) =>
        _inner.TryControlService(name, start, out failure);

    public IReadOnlyList<StartupItem>? GetStartupItems() => _inner.GetStartupItems();

    public IReadOnlyList<UserSession>? GetUserSessions() => _inner.GetUserSessions();

    /// <summary>A separate collector that restarts itself ("Restart and apply" restarts it instead of the app).</summary>
    public bool CanRestartCollector { get; set; }

    public int CollectorRestarts { get; private set; }

    public void RestartCollector() => CollectorRestarts++;

    /// <summary>When set, the collector refuses to restart with this reason.</summary>
    public string? RestartRefusal { get; set; }

    public bool TryRestartCollector(out string? failure)
    {
        failure = RestartRefusal;
        if (failure is not null)
        {
            return false;
        }

        CollectorRestarts++;
        return true;
    }

    public void Tick() => _inner.Tick();

    public void Advance(int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            _inner.Tick();
        }
    }

    public IDisposable RequestSensor(SensorId sensor) => _inner.RequestSensor(sensor);

    public void SetInteractive(bool interactive) => _inner.SetInteractive(interactive);

    public void SampleNow()
    {
        SampleNowCount++;
        _inner.SampleNow();
    }

    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => HasStarted ? _inner.GetProviderStatuses() : [];

    public SamplerStatistics GetStatistics() => _inner.GetStatistics();

    public ResourceUsage GetResourceUsage()
    {
        ResourceUsageCalls++;
        return Usage;
    }

    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        var restart = false;
        var messages = new List<string>();
        lock (_lock)
        {
            ModuleCalls.Add(new Dictionary<string, bool>(enabled));
            var next = new List<ModuleState>();
            foreach (var module in _modules)
            {
                if (!enabled.TryGetValue(module.Info.Id, out var on) || on == module.Enabled)
                {
                    next.Add(module);
                    continue;
                }

                if (on)
                {
                    next.Add(module with { Enabled = true, Loaded = true, RestartPending = false });
                    messages.Add(module.Info.Name + " turned on.");
                }
                else
                {
                    var pending = module.Loaded && module.Info.RequiresRestartToUnload;
                    restart |= pending;
                    next.Add(module with { Enabled = false, Loaded = false, RestartPending = pending, ProviderNames = [] });
                    messages.Add(module.Info.Name + " turned off.");
                }

                _settings.Modules.Enabled[module.Info.Id] = on;
            }

            _modules = next;
        }

        SettingsChanged?.Invoke();
        return new ModuleApplyResult(restart, messages);
    }

    public SettingsApplyResult ApplySettings(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SettingsCalls.Add(settings.Clone());
        var errors = SettingsValidator.Validate(settings).Concat(ExtraErrors(settings)).ToList();
        if (errors.Count > 0)
        {
            return new SettingsApplyResult(errors, []);
        }

        lock (_lock)
        {
            _settings = settings.Clone();
        }

        SettingsChanged?.Invoke();
        return new SettingsApplyResult([], RestartRequired(settings));
    }

    /// <summary>Replaces the settings as if the file had been edited by hand.</summary>
    public void EditFile(Action<HelmSettings> edit)
    {
        lock (_lock)
        {
            var next = _settings.Clone();
            edit(next);
            _settings = next;
        }

        SettingsChanged?.Invoke();
    }

    /// <summary>Starts (or ends, when <see cref="AlertEvent.Ended"/> is set) an alert and raises the event.</summary>
    public void RaiseAlert(AlertEvent alert)
    {
        lock (_lock)
        {
            var next = _alerts.Where(a => !(a.RuleId == alert.RuleId && a.Started == alert.Started)).ToList();
            next.Insert(0, alert);
            _alerts = next;
        }

        AlertChanged?.Invoke(alert);
    }

    public void Dispose() => _inner.Dispose();
}
