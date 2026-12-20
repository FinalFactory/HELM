using System.Globalization;
using Helm.App.ViewModels.Network;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.DesignData;

public sealed class FakeSessionOptions
{
    /// <summary>Clock for samples and history; a <see cref="ManualTimeProvider"/> makes everything deterministic.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>Sample on a background timer at the fast interval (demo mode). Tests call <see cref="FakeSession.Tick"/>.</summary>
    public bool AutoTick { get; init; }

    public int LogicalProcessors { get; init; } = 32;

    /// <summary>Roles that this fake machine does not have (the UI must show a dash).</summary>
    public IReadOnlySet<SensorRole>? MissingRoles { get; init; }

    public HelmSettings? Settings { get; init; }

    /// <summary>Whether the fake machine has a battery (the Power page shows its empty state without one).</summary>
    public bool Battery { get; init; } = true;

    /// <summary>
    /// Demo mode: an alert rule fires and ends periodically. Off for tests, which drive alerts themselves; the fixed
    /// demo data (modules, incidents, system lists) is there either way.
    /// </summary>
    public bool Scripted { get; init; }

    /// <summary>What the demo network offers (traffic, sockets, firewall); null offers everything.</summary>
    public DemoNetworkOptions? Network { get; init; }

    /// <summary>The platform name the session reports; null uses the OS it runs on.</summary>
    public string? PlatformName { get; init; }

    /// <summary>Whether the demo collector says it runs elevated (Network activity's elevation hints).</summary>
    public bool Elevated { get; init; }

    /// <summary>The session's diagnostics; null is the demo's one line.</summary>
    public IReadOnlyList<string>? Diagnostics { get; init; }
}

/// <summary>
/// An <see cref="IHelmSession"/> with deterministic synthetic data, for the <c>--demo</c> mode, previews and UI tests.
/// Values go through the real <see cref="SensorSampler"/> and <see cref="SensorSnapshotStore"/>, so the UI sees the
/// same snapshot types as with live data; the history is computed (<see cref="SyntheticHistory"/>). Modules switch,
/// services start and stop, "that was slow" records an incident, and with <see cref="FakeSessionOptions.Scripted"/>
/// two alert rules fire and end in turn (<see cref="DemoSystem"/> has the fixed lists). Network activity, sockets and a
/// firewall come from <see cref="DemoNetwork"/>.
/// </summary>
public sealed class FakeSession : IHelmSession, IHostNameSource
{
    private readonly Lock _tickLock = new();
    private readonly Lock _settingsLock = new();
    private readonly TimeProvider _time;
    private readonly SyntheticSignals _signals;
    private readonly SensorSampler _sampler;
    private readonly SensorSnapshotStore _store = new();
    private readonly Timer? _timer;
    private readonly bool _scripted;
    private readonly bool _windows;
    private readonly string _providerName;
    private readonly Lock _stateLock = new();
    private List<ModuleState> _modules;
    private List<AlertEvent> _alerts = [];
    private List<Incident> _incidents;
    private List<ServiceInfo> _services;
    private HelmSettings _settings;
    private SensorSnapshot _latest;
    private ProcessSnapshot _processes = ProcessSnapshot.Empty;
    private long _ticks;
    private bool _disposed;

    public FakeSession(FakeSessionOptions? options = null)
    {
        options ??= new FakeSessionOptions();
        _time = options.Time ?? TimeProvider.System;
        _settings = options.Settings?.Clone() ?? new HelmSettings();
        PlatformName = options.PlatformName ??
            (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux");
        Collector = new CollectorInfo(CollectorKind.Demo, options.Elevated, "demo data");
        Diagnostics = options.Diagnostics ?? ["Demo mode: all values are synthetic."];
        var now = _time.GetUtcNow();
        _signals = new SyntheticSignals(now);
        var provider = new SyntheticSensorProvider(_signals, _time, options.LogicalProcessors, options.MissingRoles,
            options.Battery);
        _sampler = new SensorSampler([provider], null, _time);
        _sampler.AddSink(_store);
        // On-demand sensors have history only while requested in a real store; the demo keeps none for them.
        History = new SyntheticHistory(_signals, _time, provider.Sensors.Where(static s => s.Info.Cost != SensorCost.High));
        Host = new DemoHostInfo("workstation", now - new TimeSpan(3, 4, 12, 0));
        _scripted = options.Scripted;
        _windows = PlatformName == "windows";
        _providerName = provider.Name;
        _modules = [.. DemoSystem.ModuleInfos.Select(m =>
        {
            var enabled = _settings.Modules.IsEnabled(m.Id, m.DefaultEnabled);
            return new ModuleState(m, enabled, enabled, false, enabled ? DemoSystem.ProviderNamesOf(m.Id, provider.Name) : []);
        })];
        ProcessHistory = new FakeProcessHistory(_signals, _time, History.Tiers);
        _incidents = DemoSystem.Incidents(now, ProcessHistory, _windows);
        _services = DemoSystem.Services(_windows);
        Network = new DemoNetwork(_signals, _time, _windows, options.Network);
        if (_scripted)
        {
            // The rules the scripted alerts belong to, so the alert list can describe their conditions.
            _settings.Alerts.Rules.AddRange(ScriptedRules());
        }

        _latest = _store.Capture();
        Tick();
        if (options.AutoTick)
        {
            var interval = TimeSpan.FromMilliseconds(_settings.Collection.FastIntervalMilliseconds);
            _timer = new Timer(static state => ((FakeSession)state!).Tick(), this, interval, interval);
        }
    }

    public string PlatformName { get; }

    public IHostInfo? Host { get; }

    public CollectorInfo Collector { get; }

    /// <summary>The demo network: activity history, sockets, firewall (a <see cref="DemoNetwork.DemoFirewall"/>).</summary>
    public DemoNetwork Network { get; }

    /// <summary>The demo resolves its synthetic addresses from a table, never through the real DNS.</summary>
    public IHostNameResolver HostNameResolver => Network.HostNameResolver;

    public INetworkActivity NetworkActivity => Network.Activity;

    public IReadOnlyList<NetworkConnection>? GetConnections() => Network.Connections?.GetConnections();

    public FirewallInfo? GetFirewall() => Network.Firewall?.GetInfo();

    public IReadOnlyList<FirewallRule>? GetFirewallRules() => Network.Firewall?.GetRules();

    public IReadOnlyList<BlockedConnection>? GetBlockedConnections(DateTimeOffset since) =>
        Network.Firewall is { } firewall && firewall.GetInfo().CanListBlocked ? firewall.GetBlockedConnections(since) : null;

    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        if (Network.Firewall is not { } firewall)
        {
            failure = "The firewall cannot be changed from here.";
            return false;
        }

        return firewall.TryBlockProgram(program, direction, out failure);
    }

    public bool TryRemoveFirewallRule(string id, out string? failure)
    {
        if (Network.Firewall is not { } firewall)
        {
            failure = "The firewall cannot be changed from here.";
            return false;
        }

        return firewall.TryRemoveRule(id, out failure);
    }

    public IProcessHistory ProcessHistory { get; }

    public SensorSnapshot Latest => Volatile.Read(ref _latest);

    public event Action? SampleArrived;

    public IHistoryReader History { get; }

    public ProcessSnapshot Processes => Volatile.Read(ref _processes);

    public event Action? ProcessesUpdated;

    public bool ProcessesVisible { get; set; }

    public IProcessControl? ProcessControl => null;

    public IReadOnlyList<string> Diagnostics { get; }

    public IReadOnlyList<ModuleState> Modules
    {
        get
        {
            lock (_stateLock)
            {
                return [.. _modules];
            }
        }
    }

    public HelmSettings Settings
    {
        get
        {
            lock (_settingsLock)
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
            lock (_stateLock)
            {
                return [.. _alerts];
            }
        }
    }

    public event Action<AlertEvent>? AlertChanged;

    public IReadOnlyList<Incident> Incidents
    {
        get
        {
            lock (_stateLock)
            {
                return [.. _incidents];
            }
        }
    }

    public event Action<Incident>? IncidentRecorded;

    /// <summary>Demo services start and stop (one refuses, so the failure message can be seen).</summary>
    public bool CanControlServices => true;

    public IReadOnlyList<ServiceInfo>? GetServices()
    {
        lock (_stateLock)
        {
            return [.. _services];
        }
    }

    public bool TryControlService(string name, bool start, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_stateLock)
        {
            var index = _services.FindIndex(s => s.Name == name);
            if (index < 0)
            {
                failure = "The specified service does not exist as an installed service.";
                return false;
            }

            if (DemoSystem.IsProtected(name))
            {
                failure = "Access is denied. (Demo: this service refuses, as a protected one would without elevation.)";
                return false;
            }

            var service = _services[index];
            _services[index] = service with
            {
                State = start ? ServiceState.Running : ServiceState.Stopped,
                ProcessId = start ? 9000 + index * 17 : null,
            };
            failure = null;
            return true;
        }
    }

    public IReadOnlyList<StartupItem>? GetStartupItems() => DemoSystem.StartupItems(_windows);

    public IReadOnlyList<UserSession>? GetUserSessions() => DemoSystem.Users(_windows, _signals.Anchor);

    /// <summary>
    /// "That was slow just now" in the demo: an incident with the current values of the main sensors against their
    /// last half minute, the busiest applications now, and a note that all of it is synthetic.
    /// </summary>
    public Incident? MarkSlowNow()
    {
        var snapshot = Latest;
        var now = snapshot.Sequence > 0 ? snapshot.Time : _time.GetUtcNow();
        var evidence = new List<string>();
        foreach (var role in (ReadOnlySpan<SensorRole>)[SensorRole.CpuTotalUtilization, SensorRole.MemoryUsed,
                     SensorRole.DiskTotalReadRate, SensorRole.NetworkTotalReceiveRate])
        {
            if (snapshot.Catalog.FindFirst(role) is { } sensor && Describe(sensor, snapshot, now) is { } line)
            {
                evidence.Add(line);
            }
        }

        var incident = new Incident(Guid.NewGuid(), now, IncidentKind.UserMarked, TimeSpan.Zero,
            "You marked this moment as slow" + (evidence.Count > 0 ? "; " + LowerFirst(evidence[0]) : "."), evidence,
            ["Demo mode: every value here is synthetic.",
                "Stack and wait analysis needs tracing, which is not available in this version."],
            ProcessHistory.GetTop(now, 5));
        Record(incident);
        return incident;
    }

    /// <summary>How many processes ticks a process sample takes (process interval ÷ sample interval).</summary>
    private long ProcessEvery
    {
        get
        {
            var collection = Settings.Collection;
            return Math.Max(1, collection.ProcessIntervalMilliseconds / Math.Max(1, collection.FastIntervalMilliseconds));
        }
    }

    /// <summary>Takes one sample at the clock's current time and raises the events (on the calling thread).</summary>
    public void Tick()
    {
        bool processes;
        lock (_tickLock)
        {
            if (_disposed)
            {
                return;
            }

            _sampler.SampleOnce();
            Volatile.Write(ref _latest, _store.Capture());
            processes = _ticks++ % ProcessEvery == 0;
            if (processes)
            {
                var now = _time.GetUtcNow();
                var age = _signals.AgeOf(now);
                Volatile.Write(ref _processes,
                    Network.AddProcessTraffic(SyntheticProcesses.Create(now, SyntheticSignals.Cpu(age), age)));
            }
        }

        SampleArrived?.Invoke();
        if (processes)
        {
            ProcessesUpdated?.Invoke();
        }

        if (_scripted)
        {
            Script();
        }
    }

    /// <summary>
    /// The scripted alerts of the demo: within every 90 samples "CPU busy" (warning) fires from 20 to 50 and "GPU hot"
    /// (critical) from 60 to 80, with the sensor's value at that moment; the GPU alert also records an incident, as the
    /// real collector does. Their rules' thresholds sit inside the synthetic ranges, so what the alert says stays true.
    /// </summary>
    private void Script()
    {
        var snapshot = Latest;
        var phase = (Volatile.Read(ref _ticks) - 1) % 90;
        var catalog = snapshot.Catalog;
        switch (phase)
        {
            case 20 when catalog.FindFirst(SensorRole.CpuTotalUtilization) is { } cpu:
                StartAlert("demo-cpu", "CPU busy", cpu.Id, snapshot[cpu].Raw, AlertSeverity.Warning);
                break;
            case 50:
                EndAlert("demo-cpu", snapshot.Time);
                break;
            case 60 when catalog.FindFirst(SensorRole.GpuTemperature) is { } gpu:
                StartAlert("demo-gpu", "GPU hot", gpu.Id, snapshot[gpu].Raw, AlertSeverity.Critical);
                break;
            case 80:
                EndAlert("demo-gpu", snapshot.Time);
                break;
        }
    }

    private void StartAlert(string ruleId, string name, SensorId sensor, double value, AlertSeverity severity)
    {
        var now = Latest.Time;
        var alert = new AlertEvent(ruleId, name, sensor, value, now, null, severity);
        lock (_stateLock)
        {
            _alerts.Insert(0, alert);
            if (_alerts.Count > 20)
            {
                _alerts.RemoveAt(_alerts.Count - 1);
            }
        }

        AlertChanged?.Invoke(alert);
        if (severity == AlertSeverity.Critical)
        {
            Record(new Incident(Guid.NewGuid(), now, IncidentKind.Alert, TimeSpan.Zero,
                $"Alert \"{name}\" started: {Describe(sensor, value)}.", [],
                ["Demo mode: every value here is synthetic."], ProcessHistory.GetTop(now, 5)));
        }
    }

    private void EndAlert(string ruleId, DateTimeOffset now)
    {
        AlertEvent? ended = null;
        lock (_stateLock)
        {
            var index = _alerts.FindIndex(a => a.RuleId == ruleId && a.IsActive);
            if (index >= 0)
            {
                ended = _alerts[index] with { Ended = now };
                _alerts[index] = ended;
            }
        }

        if (ended is not null)
        {
            AlertChanged?.Invoke(ended);
        }
    }

    private void Record(Incident incident)
    {
        lock (_stateLock)
        {
            _incidents.Insert(0, incident);
            if (_incidents.Count > 100)
            {
                _incidents.RemoveAt(_incidents.Count - 1);
            }
        }

        IncidentRecorded?.Invoke(incident);
    }

    private static List<AlertRule> ScriptedRules() =>
    [
        new() { Id = "demo-cpu", Name = "CPU busy", Sensor = "role:CpuTotalUtilization", Threshold = 15, DurationSeconds = 10 },
        new()
        {
            Id = "demo-gpu", Name = "GPU hot", Sensor = "role:GpuTemperature", Threshold = 40, DurationSeconds = 10,
            Severity = AlertSeverity.Critical,
        },
    ];

    /// <summary>"CPU utilization is 42.1 % (last 30 s: 18.0–55.3 %)": the value now against the recent range.</summary>
    private string? Describe(SensorDescriptor sensor, SensorSnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot[sensor].TryGet(out var value))
        {
            return null;
        }

        Span<HistoryPoint> points = stackalloc HistoryPoint[32];
        var count = History.Tiers.Count > 0
            ? History.Read(sensor.Id, now - TimeSpan.FromSeconds(30), now, History.Tiers[0].Resolution, points)
            : 0;
        double min = double.MaxValue, max = double.MinValue;
        for (var i = 0; i < count; i++)
        {
            if (!points[i].IsGap)
            {
                min = Math.Min(min, points[i].Min);
                max = Math.Max(max, points[i].Max);
            }
        }

        var text = RoleTitle(sensor) + " is " + SensorFormatter.Format(new SensorValue(value), sensor);
        return min <= max
            ? text + " (last 30 s: " + SensorFormatter.Format(new SensorValue(min), sensor) + " to " +
              SensorFormatter.Format(new SensorValue(max), sensor) + ")."
            : text + ".";
    }

    private string Describe(SensorId sensor, double value) =>
        Latest.Catalog.TryGetSensor(sensor, out var descriptor)
            ? Title(descriptor, Latest.Catalog) + " was " + SensorFormatter.Format(new SensorValue(value), descriptor)
            : sensor.Value + " was " + value.ToString("0.0", CultureInfo.InvariantCulture);

    private static string RoleTitle(SensorDescriptor sensor) => sensor.Role switch
    {
        SensorRole.CpuTotalUtilization => "CPU utilization",
        SensorRole.MemoryUsed => "Memory used",
        SensorRole.DiskTotalReadRate => "Disk read",
        SensorRole.NetworkTotalReceiveRate => "Network receive",
        _ => sensor.Name,
    };

    private static string Title(SensorDescriptor sensor, SensorCatalog catalog) =>
        catalog.TryGetComponent(sensor.Component, out var component) && component.Name.Length > 0 &&
        !sensor.Name.StartsWith(component.Name, StringComparison.OrdinalIgnoreCase)
            ? component.Name + " " + LowerFirst(sensor.Name)
            : sensor.Name;

    private static string LowerFirst(string text) =>
        text.Length > 1 && char.IsUpper(text[0]) && !char.IsUpper(text[1])
            ? char.ToLowerInvariant(text[0]) + text[1..]
            : text;

    public IDisposable RequestSensor(SensorId sensor) => _sampler.Request(sensor);

    /// <summary>The last value passed to <see cref="SetInteractive"/>; the fake does not change its interval.</summary>
    public bool IsInteractive { get; private set; } = true;

    public void SetInteractive(bool interactive) => IsInteractive = interactive;

    public void SampleNow() => Tick();

    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => _sampler.GetProviderStatuses();

    public SamplerStatistics GetStatistics() => _sampler.GetStatistics();

    public ResourceUsage GetResourceUsage() =>
        new(double.NaN, 0, 0, 0, _sampler.GetStatistics().AverageTickDuration);

    /// <summary>
    /// Switches demo modules like the real manager does (the NVML-like module keeps its memory until a restart); the
    /// synthetic values themselves do not change.
    /// </summary>
    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        var restart = false;
        var messages = new List<string>();
        lock (_stateLock)
        {
            var next = new List<ModuleState>(_modules.Count);
            foreach (var module in _modules)
            {
                if (!enabled.TryGetValue(module.Info.Id, out var on) || on == module.Enabled)
                {
                    next.Add(module);
                    continue;
                }

                if (on)
                {
                    next.Add(module with
                    {
                        Enabled = true, Loaded = true, RestartPending = false,
                        ProviderNames = DemoSystem.ProviderNamesOf(module.Info.Id, _providerName),
                    });
                    messages.Add(module.Info.Name + " turned on.");
                }
                else
                {
                    var pending = module.Loaded && module.Info.RequiresRestartToUnload;
                    restart |= pending;
                    next.Add(module with { Enabled = false, Loaded = false, RestartPending = pending, ProviderNames = [] });
                    messages.Add(module.Info.Name + " turned off." +
                        (pending ? " Its library stays loaded until HELM restarts." : ""));
                }

                lock (_settingsLock)
                {
                    _settings.Modules.Enabled[module.Info.Id] = on;
                }
            }

            _modules = next;
        }

        if (messages.Count > 0)
        {
            messages.Add("Demo mode: the synthetic values do not change.");
        }

        SettingsChanged?.Invoke();
        return new ModuleApplyResult(restart, messages);
    }

    public SettingsApplyResult ApplySettings(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_settingsLock)
        {
            _settings = settings.Clone();
        }

        SettingsChanged?.Invoke();
        return new SettingsApplyResult([], []);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_tickLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _sampler.Dispose();
        }
    }

    private sealed class DemoHostInfo(string hostName, DateTimeOffset bootTime) : IHostInfo
    {
        public string HostName { get; } = hostName;
        public string OsName => "Demo";
        public string OsVersion => "1.0";
        public DateTimeOffset? BootTime { get; } = bootTime;
    }
}
