using System.Collections.Concurrent;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Platform;
using Helm.Runtime.Settings;

namespace Helm.Runtime;

/// <summary>
/// <see cref="IHelmSession"/> with the engine running in this process (the app without a collector, or the collector
/// itself). Composes the platform services, the sampler and its engine, the latest-value store, history, the process
/// tracker, alerts, incidents, modules and the settings file, and keeps them in line with the settings, also when the
/// file is edited by hand.
/// </summary>
/// <remarks>
/// <para>
/// <b>Start.</b> <see cref="Start"/> returns at once: settings, history and the latest-value store are ready, and the
/// platform (its services, modules and providers, which take a few hundred milliseconds) starts on a background
/// thread, followed by the first sample. Until then <see cref="Latest"/> is empty and <see cref="Processes"/> is
/// empty; <see cref="SampleArrived"/> is raised after the first tick. Members that need the platform
/// (<see cref="PlatformName"/>, <see cref="Host"/>, <see cref="Modules"/>, <see cref="Diagnostics"/>,
/// <see cref="Incidents"/>, <see cref="ProcessHistory"/>, <see cref="ProcessControl"/>, the system lists, the
/// network and firewall members, the apply methods and <see cref="MarkSlowNow"/>) wait for the platform to have
/// started; the rest never wait.
/// </para>
/// <para>
/// <b>Slow members.</b> <see cref="GetConnections"/> lists every socket (milliseconds, allocates);
/// <see cref="GetFirewallRules"/> and <see cref="GetBlockedConnections"/> ask the OS firewall (Windows: hundreds of
/// rules, the security event log; up to a few hundred milliseconds); <see cref="TryBlockProgram"/> and
/// <see cref="TryRemoveFirewallRule"/> change the firewall and may wait for an elevation prompt. Call them off the UI
/// thread. Platform exceptions from these become null (or false) plus a line in <see cref="Diagnostics"/>.
/// </para>
/// <para>
/// <b>Network activity.</b> When the platform lists connections or measures per-process traffic, a
/// <see cref="NetworkActivityRecorder"/> scans on a thread-pool timer (<c>collection.network_activity</c>, every
/// <c>collection.network_activity_interval_milliseconds</c> in the background (default 30 s), every 2 s while
/// interactive) and keeps its files next to the history (<c>network-activity.bin</c>,
/// <c>network-activity.connections</c>). While it runs, processes are read in the background too (at the background
/// process interval), so sockets are attributed through a current process list; <see cref="GetConnections"/> answers
/// with its latest listing while that is at most 2 s old.
/// </para>
/// <para>
/// <b>Costly process fields.</b> Expensive process fields (GUI objects) and per-process GPU use are read only while
/// a window shows the process list with a column that needs them (<see cref="ProcessColumnFields"/>).
/// </para>
/// <para>
/// <b>Budget.</b> With <see cref="LocalSessionOptions.EnforceBudget"/> (the collector), a <see cref="BudgetGovernor"/>
/// slows background sampling while the process is over its CPU budget and reports it in <see cref="Diagnostics"/>.
/// </para>
/// <para>
/// Thread-safe, as the interface requires. Events are raised on the sampling thread (samples, processes, alerts) or
/// on a thread-pool thread (settings file changes).
/// </para>
/// </remarks>
public sealed class LocalSession : IHelmSession
{
    /// <summary>A network activity listing at most this old answers <see cref="GetConnections"/>.</summary>
    private static readonly TimeSpan RecentListingAge = TimeSpan.FromSeconds(2);

    /// <summary>Network activity scans while a window is open (or at the setting's interval when that is shorter).</summary>
    private static readonly TimeSpan InteractiveNetworkInterval = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly LocalSessionOptions _options;
    private readonly SettingsStore? _store;
    private readonly SensorSampler _sampler;
    private readonly SensorEngine _engine;
    private readonly SensorSnapshotStore _snapshots;
    private readonly HistoryStore? _history;
    private readonly HistorySettings _historyAtStart;
    private readonly RunMode _runModeAtStart;
    private readonly AlertEvaluator _alerts;
    private readonly SelfAccounting _self;
    private readonly BudgetGovernor? _governor;
    private readonly BudgetCheck? _budgetCheck;
    private readonly ManualResetEventSlim _ready = new();
    private readonly List<string> _startDiagnostics = [];
    private readonly ConcurrentDictionary<string, string> _featureErrors = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _settingsMessages = [];
    private string? _servicesUnavailable;
    private HelmSettings _settings;
    private bool _interactive;
    private bool _processesVisible;
    private int _disposed;
    private Thread? _starter;

    // Set by the start thread before _ready is set; read after WaitReady (or null-checked where no wait happens).
    private PlatformServices _services = null!;
    private ModuleManager _modules = null!;
    private IncidentRecorder _incidents = null!;
    private ProcessTracker? _processes;
    private ProcessHistory? _processHistory;
    private IProcessSourceOptions? _processOptions;
    private NetworkActivityRecorder? _network;
    private Timer? _networkTimer;
    private TimeSpan _networkPeriod = Timeout.InfiniteTimeSpan;
    private int _networkScanning;

    private LocalSession(LocalSessionOptions options)
    {
        _options = options;
        var settingsPath = options.SettingsPath ?? (options.InMemory ? null : SettingsStore.DefaultPath);
        _store = settingsPath is null ? null : new SettingsStore(settingsPath);
        _settings = LoadInitialSettings();
        _interactive = options.Interactive;
        _historyAtStart = _settings.Clone().History;
        _runModeAtStart = _settings.Collection.RunMode;

        _sampler = new SensorSampler([]);
        _history = CreateHistory(options);
        _snapshots = new SensorSnapshotStore();
        _alerts = new AlertEvaluator();
        _alerts.Configure(_settings.Alerts);
        _self = new SelfAccounting();
        if (options.EnforceBudget)
        {
            _governor = new BudgetGovernor();
            _governor.SetInteractive(_interactive);
            _budgetCheck = new BudgetCheck(this);
        }

        _alerts.AlertChanged += OnAlertChanged;
        _snapshots.Updated += () => SampleArrived?.Invoke();
        _engine = new SensorEngine(_sampler, SamplingInterval(_settings, _interactive));
        if (_store is not null)
        {
            // From the start, so an edit while the platform starts is not missed; the handler waits for the start.
            _store.FileChanged += OnSettingsFileChanged;
        }
    }

    /// <summary>
    /// Creates the session and starts the platform and sampling in the background (see the remarks): returns without
    /// waiting for the platform.
    /// </summary>
    public static LocalSession Start(LocalSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var session = new LocalSession(options);
        try
        {
            var starter = new Thread(session.Initialize) { IsBackground = true, Name = "HELM start" };
            session._starter = starter;
            starter.Start();
            return session;
        }
        catch
        {
            session._ready.Set();
            session.Dispose();
            throw;
        }
    }

    public bool IsReady => _ready.IsSet;

    public string PlatformName
    {
        get
        {
            WaitReady();
            return _services.PlatformName;
        }
    }

    public IHostInfo? Host
    {
        get
        {
            WaitReady();
            return _services.Get<IHostInfo>();
        }
    }

    public IProcessHistory ProcessHistory
    {
        get
        {
            WaitReady();
            return (IProcessHistory?)_processHistory ?? EmptyProcessHistory.Instance;
        }
    }

    public CollectorInfo Collector { get; } =
        new(CollectorKind.InProcess, Environment.IsPrivilegedProcess, "in-process");

    public SensorSnapshot Latest => _snapshots.Capture();

    public event Action? SampleArrived;

    public IHistoryReader History => (IHistoryReader?)_history ?? EmptyHistoryReader.Instance;

    public ProcessSnapshot Processes => Volatile.Read(ref _processes)?.Latest ?? ProcessSnapshot.Empty;

    public event Action? ProcessesUpdated;

    public bool ProcessesVisible
    {
        get
        {
            lock (_lock)
            {
                return _processesVisible;
            }
        }
        set
        {
            lock (_lock)
            {
                _processesVisible = value;
                UpdateProcessTracker();
            }
        }
    }

    public IProcessControl? ProcessControl
    {
        get
        {
            WaitReady();
            return _services.Get<IProcessControl>();
        }
    }

    public IReadOnlyList<string> Diagnostics
    {
        get
        {
            WaitReady();
            var messages = new List<string>(_services.Diagnostics);
            lock (_lock)
            {
                messages.AddRange(_startDiagnostics);
                messages.AddRange(_settingsMessages);
            }

            if (_governor is not null)
            {
                messages.AddRange(_governor.Messages);
            }

            if (_history?.Diagnostic is { } history)
            {
                messages.Add("History: " + history);
            }

            if (_processHistory?.Diagnostic is { } processHistory)
            {
                messages.Add("Process history: " + processHistory);
            }

            if (_incidents.Diagnostic is { } incidents)
            {
                messages.Add("Incidents: " + incidents);
            }

            if (_processes?.Diagnostic is { } processes)
            {
                messages.Add("Processes: " + processes);
            }

            if (_network?.Diagnostic is { } network)
            {
                messages.Add("Network activity: " + network);
            }

            messages.AddRange(_featureErrors.Values);

            if (_engine.LastError is { } engine)
            {
                messages.Add("Sampling: " + engine);
            }

            return messages;
        }
    }

    public IReadOnlyList<ModuleState> Modules
    {
        get
        {
            WaitReady();
            return _modules.Modules;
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

    public IReadOnlyList<AlertEvent> Alerts => _alerts.Events;

    public event Action<AlertEvent>? AlertChanged;

    public IReadOnlyList<Incident> Incidents
    {
        get
        {
            WaitReady();
            return _incidents.Incidents;
        }
    }

    public event Action<Incident>? IncidentRecorded;

    public bool CanControlServices
    {
        get
        {
            WaitReady();
            return _services.Has<IServiceControl>();
        }
    }

    public IReadOnlyList<ServiceInfo>? GetServices()
    {
        WaitReady();
        if (_services.Get<IServiceList>() is not { } list)
        {
            return null;
        }

        try
        {
            var services = list.GetServices();
            Volatile.Write(ref _servicesUnavailable, null);
            return services;
        }
        catch (IOException ex)
        {
            // IServiceList: the service manager itself could not be queried; its message is for the user.
            Volatile.Write(ref _servicesUnavailable, ex.Message);
            return null;
        }
    }

    public string? ServicesUnavailableReason => Volatile.Read(ref _servicesUnavailable);

    public bool TryControlService(string name, bool start, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        WaitReady();
        if (_services.Get<IServiceControl>() is not { } control)
        {
            failure = "Services cannot be controlled on this platform.";
            return false;
        }

        return start ? control.TryStart(name, out failure) : control.TryStop(name, out failure);
    }

    public IReadOnlyList<StartupItem>? GetStartupItems()
    {
        WaitReady();
        return _services.Get<IStartupItems>()?.GetStartupItems();
    }

    public IReadOnlyList<UserSession>? GetUserSessions()
    {
        WaitReady();
        return _services.Get<IUserSessions>()?.GetSessions();
    }

    /// <summary>Records an incident from the last seconds of data ("that was slow just now").</summary>
    public Incident? MarkSlowNow()
    {
        WaitReady();
        ThrowIfDisposed();
        return _incidents.MarkSlowNow();
    }

    /// <summary>
    /// Current sockets with their owning process: the network activity's latest listing when it is at most
    /// <see cref="RecentListingAge"/> old (it lists every 2 s while a window is open), else a listing of its own. Slow
    /// (lists every socket): call off the UI thread.
    /// </summary>
    public IReadOnlyList<NetworkConnection>? GetConnections()
    {
        WaitReady();
        if (_services.Get<INetworkConnectionSource>() is not { } source)
        {
            return null;
        }

        if (_network?.RecentConnections(RecentListingAge) is { } recent)
        {
            _featureErrors.TryRemove(nameof(GetConnections), out _);
            return recent;
        }

        return Feature(nameof(GetConnections), "Connections could not be listed", source.GetConnections);
    }

    public INetworkActivity NetworkActivity
    {
        get
        {
            WaitReady();
            return (INetworkActivity?)_network ?? EmptyNetworkActivity.Instance;
        }
    }

    public FirewallInfo? GetFirewall()
    {
        WaitReady();
        return _services.Get<IFirewall>() is { } firewall
            ? Feature(nameof(GetFirewall), "The firewall could not be read", firewall.GetInfo)
            : null;
    }

    /// <summary>Firewall rules. Slow (hundreds of rules on Windows): call off the UI thread.</summary>
    public IReadOnlyList<FirewallRule>? GetFirewallRules()
    {
        WaitReady();
        return _services.Get<IFirewall>() is { } firewall
            ? Feature(nameof(GetFirewallRules), "Firewall rules could not be read", firewall.GetRules)
            : null;
    }

    /// <summary>
    /// Recently blocked connections, or null when the firewall cannot list them (<see cref="FirewallInfo.CanListBlocked"/>).
    /// Slow (reads the OS log): call off the UI thread.
    /// </summary>
    public IReadOnlyList<BlockedConnection>? GetBlockedConnections(DateTimeOffset since)
    {
        WaitReady();
        if (_services.Get<IFirewall>() is not { } firewall)
        {
            return null;
        }

        return Feature(nameof(GetBlockedConnections), "Blocked connections could not be listed",
            () => firewall.GetInfo().CanListBlocked ? firewall.GetBlockedConnections(since) : null);
    }

    /// <summary>Blocks a program in the firewall. May wait for an elevation prompt: call off the UI thread.</summary>
    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        WaitReady();
        if (_services.Get<IFirewall>() is not { } firewall)
        {
            failure = "This platform offers no firewall access.";
            return false;
        }

        try
        {
            return firewall.TryBlockProgram(program, direction, out failure);
        }
#pragma warning disable CA1031 // A platform failure is the answer to the user's action, not a crash.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = $"The firewall rule could not be added: {ex.Message}";
            return false;
        }
    }

    /// <summary>Removes a firewall rule HELM created. May wait for an elevation prompt: call off the UI thread.</summary>
    public bool TryRemoveFirewallRule(string id, out string? failure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        WaitReady();
        if (_services.Get<IFirewall>() is not { } firewall)
        {
            failure = "This platform offers no firewall access.";
            return false;
        }

        try
        {
            return firewall.TryRemoveRule(id, out failure);
        }
#pragma warning disable CA1031 // A platform failure is the answer to the user's action, not a crash.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = $"The firewall rule could not be removed: {ex.Message}";
            return false;
        }
    }

    public IDisposable RequestSensor(SensorId sensor) => _sampler.Request(sensor);

    public void SetInteractive(bool interactive)
    {
        lock (_lock)
        {
            ThrowIfDisposed();
            _interactive = interactive;
            _governor?.SetInteractive(interactive);
            ApplyIntervals();
        }
    }

    public void SampleNow()
    {
        ThrowIfDisposed();
        _engine.SampleNow();
    }

    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => _sampler.GetProviderStatuses();

    public SamplerStatistics GetStatistics() => _sampler.GetStatistics();

    public ResourceUsage GetResourceUsage()
    {
        _self.Record();
        var (privateBytes, workingSet) = _self.Memory();
        var onDisk = Math.Max(0, _history?.FileBytes ?? 0) + Math.Max(0, Volatile.Read(ref _processHistory)?.FileBytes ?? 0) +
            (_ready.IsSet ? _incidents.FileBytes : 0) + Math.Max(0, Volatile.Read(ref _network)?.FileBytes ?? 0);
        return new ResourceUsage(_self.CpuPercentOfOneCore(), privateBytes, workingSet, (ulong)onDisk,
            _sampler.GetStatistics().AverageTickDuration);
    }

    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled)
    {
        ArgumentNullException.ThrowIfNull(enabled);
        WaitReady();
        ModuleApplyResult result;
        lock (_lock)
        {
            ThrowIfDisposed();
            var next = _settings.Clone();
            result = _modules.Apply(enabled, next.Modules);
            if (TrySave(next) is { } failure)
            {
                result = result with { Messages = [.. result.Messages, failure] };
            }
            else
            {
                // The file is valid and current now: an earlier "settings file not used" message no longer holds.
                _settingsMessages = RestartMessages(next);
            }

            _settings = next;
        }

        SettingsChanged?.Invoke();
        return result;
    }

    public SettingsApplyResult ApplySettings(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = SettingsValidator.Validate(settings);
        if (errors.Count > 0)
        {
            return new SettingsApplyResult(errors, []);
        }

        WaitReady();
        var next = settings.Clone();
        List<string> restart;
        lock (_lock)
        {
            ThrowIfDisposed();
            // Saved first: when the file cannot be written nothing changes, so the UI and the file never disagree.
            if (TrySave(next) is { } failure)
            {
                return new SettingsApplyResult([failure], []);
            }

            var modules = ApplyLive(next);
            restart = RestartRequired(next);
            // The file is valid and current now: an earlier "settings file not used" message no longer holds.
            _settingsMessages = RestartMessages(next);
            if (modules.RestartRecommended)
            {
                restart.AddRange(_modules.Modules.Where(static m => m.RestartPending)
                    .Select(static m => $"modules.enabled.{m.Info.Id} (part of its memory is released only by a restart)"));
            }
        }

        SettingsChanged?.Invoke();
        return new SettingsApplyResult([], restart);
    }

    /// <summary>
    /// Stops sampling, then flushes the history, then releases the platform. In this order no tick can touch a
    /// released source or a closed history file. Waits for a start still in progress.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_store is not null)
        {
            _store.FileChanged -= OnSettingsFileChanged;
            _store.Dispose();
        }

        // The start thread checks _disposed before it starts sampling; whatever it created is released below.
        if (_starter is { } starter && Thread.CurrentThread != starter)
        {
            starter.Join();
        }

        // No scan may start after this; one in progress finishes before the recorder closes its files.
        if (_networkTimer is { } timer)
        {
            using var stopped = new ManualResetEvent(false);
            if (timer.Dispose(stopped))
            {
                stopped.WaitOne();
            }
        }

        // Stops the sampling thread and disposes the sampler with its providers.
        _engine.Dispose();
        // Stops hang polling (which reads the process history) and writes the incident file.
        _incidents?.Dispose();
        _history?.Flush();
        _history?.Dispose();
        _processHistory?.Dispose();
        _network?.Dispose();
        _processes?.Dispose();
        _self.Dispose();
        _services?.Dispose();
        // Anyone still waiting for the start sees the disposed session now.
        _ready.Set();
    }

    // ---- Start ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The start thread: platform services, modules, process tracking and incidents, then the first sample. A
    /// platform that fails to start leaves a session without sensors that says why, instead of no session at all.
    /// </summary>
    private void Initialize()
    {
        HelmSettings settings;
        lock (_lock)
        {
            settings = _settings;
        }

        PlatformServices services;
        ModuleManager modules;
        try
        {
            services = (_options.Services ?? HelmPlatform.CreateServices)();
            try
            {
                modules = new ModuleManager(services, _sampler);
                modules.Apply(settings.Modules);
            }
            catch
            {
                services.Dispose();
                throw;
            }
        }
#pragma warning disable CA1031 // Any platform failure becomes a session without sensors and a diagnostic, not a crash.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            services = PlatformBuilder.Build(new FailedBackend($"The platform could not start: {ex.GetType().Name}: {ex.Message}"));
            modules = new ModuleManager(services, _sampler);
            modules.Apply(settings.Modules);
        }

        _services = services;
        _modules = modules;
        if (services.TryGet<IProcessSource>(out var processSource))
        {
            var processors = services.Get<ICpuSource>()?.Info.LogicalProcessorCount ?? Environment.ProcessorCount;
            _processOptions = services.Get<IProcessSourceOptions>() ?? processSource as IProcessSourceOptions;
            var tracker = new ProcessTracker(processSource, Math.Max(1, processors), metricSources:
                services.GetAll<IProcessMetricSource>(), options: _processOptions);
            var processHistory = CreateProcessHistory(_options, settings);
            if (processHistory is not null)
            {
                // Subscribed first: the sample is in the process history before ProcessesUpdated is raised.
                tracker.Updated += () => processHistory.Record(tracker.Latest);
            }

            tracker.Updated += () => ProcessesUpdated?.Invoke();
            _processHistory = processHistory;
            Volatile.Write(ref _processes, tracker);
        }

        _network = CreateNetworkActivity(_options, settings, services);
        if (_network is not null)
        {
            _networkTimer = new Timer(static state => ((LocalSession)state!).ScanNetwork(), this,
                Timeout.Infinite, Timeout.Infinite);
        }

        _incidents = CreateIncidentRecorder(_options, settings, services);
        _incidents.IncidentRecorded += incident => IncidentRecorded?.Invoke(incident);

        // History first and the latest values last: a view that reacts to SampleArrived finds the tick in history.
        if (_history is not null)
        {
            _sampler.AddSink(_history);
        }

        if (_processes is not null)
        {
            _sampler.AddSink(_processes);
        }

        // Before the alerts: an alert that starts records an incident that already sees this tick.
        _sampler.AddSink(_incidents);
        _sampler.AddSink(_alerts);
        _sampler.AddSink(new SelfAccountingSink(this));
        _sampler.AddSink(_snapshots);

        lock (_lock)
        {
            // Settings, interactivity and process visibility may have changed while the platform started.
            ConfigureIncidents(_settings);
            ApplyIntervals();
            _incidents.SetInteractive(_interactive);
        }

        _ready.Set();
        if (Volatile.Read(ref _disposed) == 0)
        {
            _engine.Start();
        }
    }

    /// <summary>Blocks until the platform has started (see the remarks). Never call while holding <see cref="_lock"/>.</summary>
    private void WaitReady()
    {
        if (!_ready.IsSet)
        {
            _ready.Wait();
        }
    }

    // ---- Construction helpers ------------------------------------------------------------------------------------

    private HelmSettings LoadInitialSettings()
    {
        if (_store is null)
        {
            return new HelmSettings();
        }

        var result = _store.TryLoad();
        if (result.Settings is { } settings)
        {
            return settings;
        }

        // An invalid file is kept as it is (the user may be halfway through an edit); HELM runs on defaults and says so.
        _settingsMessages = [.. result.Errors.Select(static e => "Settings file not used, defaults apply: " + e)];
        return new HelmSettings();
    }

    private HistoryStore? CreateHistory(LocalSessionOptions options)
    {
        var history = _settings.History;
        if (!history.Enabled)
        {
            return null;
        }

        var tiers = HistoryTiers(history);
        var path = HistoryFilePath(options, history);
        var maxBytes = (long)history.MaxDiskMegabytes << 20;
        try
        {
            if (path is not null)
            {
                HelmPaths.CreateStateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            }

            return new HistoryStore(new HistoryStoreOptions { FilePath = path, Tiers = tiers, MaxFileBytes = maxBytes });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Live values matter more than history: fall back to memory and say why.
            _startDiagnostics.Add($"History file {path} cannot be used ({ex.Message}); history is kept in memory " +
                "until HELM exits.");
            return new HistoryStore(new HistoryStoreOptions { Tiers = tiers, MaxFileBytes = maxBytes });
        }
    }

    private static HistoryTier[] HistoryTiers(HistorySettings history) =>
    [
        new(TimeSpan.FromSeconds(history.Tier0ResolutionSeconds), history.Tier0Buckets),
        new(TimeSpan.FromSeconds(history.Tier1ResolutionSeconds), history.Tier1Buckets),
        new(TimeSpan.FromSeconds(history.Tier2ResolutionSeconds), history.Tier2Buckets),
    ];

    /// <summary>The sensor history file, or null with <see cref="LocalSessionOptions.InMemory"/>.</summary>
    private static string? HistoryFilePath(LocalSessionOptions options, HistorySettings history) =>
        options.InMemory ? null : options.HistoryPath ?? (history.Directory.Length > 0
            ? Path.Combine(history.Directory, HelmPaths.HistoryFileName)
            : HelmPaths.DefaultHistoryPath);

    /// <summary>
    /// Per-process history (top-N applications by CPU) in its own fixed-size file next to the sensor history, with
    /// the sensor history's tiers minus those finer than processes are read. Null when history is off.
    /// </summary>
    private ProcessHistory? CreateProcessHistory(LocalSessionOptions options, HelmSettings settings)
    {
        var history = settings.History;
        if (!history.Enabled)
        {
            return null;
        }

        var collection = settings.Collection;
        var tiers = ProcessHistoryOptions.TiersFor(HistoryTiers(history));
        var historyPath = HistoryFilePath(options, history);
        var path = historyPath is null ? null
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(historyPath))!, HelmPaths.ProcessHistoryFileName);
        var maxBytes = (long)history.ProcessHistoryMegabytes << 20;
        try
        {
            return new ProcessHistory(new ProcessHistoryOptions
            {
                FilePath = path,
                Tiers = tiers,
                MaxFileBytes = maxBytes,
                TopN = collection.PerProcessHistoryTopN,
                BackgroundThresholdPercent = collection.PerProcessHistoryThresholdPercent,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            lock (_lock)
            {
                _startDiagnostics.Add($"Process history file {path} cannot be used ({ex.Message}); it is kept in " +
                    "memory until HELM exits.");
            }

            return new ProcessHistory(new ProcessHistoryOptions { Tiers = tiers, MaxFileBytes = maxBytes });
        }
    }

    /// <summary>
    /// Network activity, when the platform lists connections or measures per-process traffic: files next to the
    /// history (in memory with <see cref="LocalSessionOptions.InMemory"/> or with history off).
    /// </summary>
    private NetworkActivityRecorder? CreateNetworkActivity(LocalSessionOptions options, HelmSettings settings,
        PlatformServices services)
    {
        var connections = services.Get<INetworkConnectionSource>();
        var tracker = _processes;
        if (connections is null && tracker is not { HasNetworkMetrics: true })
        {
            return null;
        }

        var history = settings.History;
        var historyPath = history.Enabled ? HistoryFilePath(options, history) : null;
        var path = historyPath is null ? null
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(historyPath))!, HelmPaths.NetworkActivityFileName);
        var tiers = ProcessHistoryOptions.TiersFor(HistoryTiers(history));
        ProcessSnapshot Latest() => tracker?.Latest ?? ProcessSnapshot.Empty;
        try
        {
            if (path is not null)
            {
                HelmPaths.CreateStateDirectory(Path.GetDirectoryName(path)!);
            }

            return new NetworkActivityRecorder(new NetworkActivityOptions { FilePath = path, Tiers = tiers }, connections,
                Latest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            lock (_lock)
            {
                _startDiagnostics.Add($"Network activity file {path} cannot be used ({ex.Message}); it is kept in " +
                    "memory until HELM exits.");
            }

            return new NetworkActivityRecorder(new NetworkActivityOptions { Tiers = tiers }, connections, Latest);
        }
    }

    /// <summary>One network activity scan (thread-pool timer). Never throws: a timer callback must not end the process.</summary>
    private void ScanNetwork()
    {
        if (Volatile.Read(ref _disposed) != 0 || _network is not { } network ||
            Interlocked.Exchange(ref _networkScanning, 1) != 0)
        {
            return;
        }

        try
        {
            network.Scan();
            _featureErrors.TryRemove(nameof(ScanNetwork), out _);
        }
#pragma warning disable CA1031 // See the summary; the failure is reported in the diagnostics.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _featureErrors[nameof(ScanNetwork)] = $"Network activity scan failed: {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            Volatile.Write(ref _networkScanning, 0);
        }
    }

    /// <summary>
    /// Calls an optional platform feature: its exception becomes null and a diagnostic (cleared by the next success).
    /// </summary>
    private T? Feature<T>(string member, string what, Func<T?> call)
        where T : class
    {
        try
        {
            var result = call();
            _featureErrors.TryRemove(member, out _);
            return result;
        }
#pragma warning disable CA1031 // Optional platform features fail in many ways (COM, permissions, parsing); all mean "not available".
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _featureErrors[member] = $"{what}: {ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>Stall diagnosis: incidents in a file next to the history (none with <see cref="LocalSessionOptions.InMemory"/>).</summary>
    private IncidentRecorder CreateIncidentRecorder(LocalSessionOptions options, HelmSettings settings,
        PlatformServices services)
    {
        var historyPath = HistoryFilePath(options, settings.History);
        var path = historyPath is null ? null
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(historyPath))!, HelmPaths.IncidentsFileName);
        var diagnosis = settings.Diagnosis;
        var detector = services.Get<IHangDetector>();
        if (detector is not null && OperatingSystem.IsWindows() && !Environment.UserInteractive)
        {
            // A Windows service runs in session 0 without a desktop: it sees no user windows, so polling costs CPU
            // for nothing.
            detector = null;
            lock (_lock)
            {
                _startDiagnostics.Add("Hung windows are not watched: this collector runs without a desktop (a " +
                    "Windows service sees no user windows).");
            }
        }

        return new IncidentRecorder(new IncidentRecorderOptions
        {
            Window = TimeSpan.FromSeconds(diagnosis.IncidentWindowSeconds),
            ExpectedInterval = FastestInterval(settings),
            ProcessHistory = _processHistory,
            HangDetector = detector,
            HangDetection = diagnosis.Tracing != TracingMode.Off,
            HangThreshold = TimeSpan.FromMilliseconds(diagnosis.HangThresholdMilliseconds),
            Interactive = Volatile.Read(ref _interactive),
            IsElevated = Environment.IsPrivilegedProcess,
            FilePath = path,
        });
    }

    private static TimeSpan FastestInterval(HelmSettings settings) => TimeSpan.FromMilliseconds(Math.Min(
        settings.Collection.FastIntervalMilliseconds, settings.Collection.SlowIntervalMilliseconds));

    // ---- Running -------------------------------------------------------------------------------------------------

    /// <summary>Caller holds the lock; the incident recorder exists (after the start).</summary>
    private void ConfigureIncidents(HelmSettings settings)
    {
        var diagnosis = settings.Diagnosis;
        _incidents.Configure(TimeSpan.FromSeconds(diagnosis.IncidentWindowSeconds), FastestInterval(settings),
            TimeSpan.FromMilliseconds(diagnosis.HangThresholdMilliseconds), diagnosis.Tracing != TracingMode.Off);
    }

    /// <summary>An alert that starts is also an incident (spec section 12: triggers).</summary>
    private void OnAlertChanged(AlertEvent alert)
    {
        AlertChanged?.Invoke(alert);
        if (alert.IsActive && _ready.IsSet)
        {
            _incidents.RecordAlert(alert.RuleName, alert.Sensor, alert.Value, alert.Started);
        }
    }

    private void OnSettingsFileChanged()
    {
        if (Volatile.Read(ref _disposed) != 0 || _store is null)
        {
            return;
        }

        WaitReady();
        lock (_lock)
        {
            if (_disposed != 0)
            {
                return;
            }

            // Loaded under the lock: an ApplySettings that saved meanwhile has either finished (and this reads its
            // file) or waits, so an older file content can never overwrite newer applied settings.
            var result = _store.TryLoad();
            if (result.Settings is not { } settings)
            {
                // Keep running on the last good settings until the file is valid again.
                _settingsMessages = [.. result.Errors.Select(static e => "Settings file not applied: " + e)];
                return;
            }

            ApplyLive(settings);
            _settingsMessages = RestartMessages(settings);
        }

        SettingsChanged?.Invoke();
    }

    /// <summary>Applies what can change while running and makes <paramref name="settings"/> current. Caller holds the lock.</summary>
    private ModuleApplyResult ApplyLive(HelmSettings settings)
    {
        _settings = settings;
        ApplyIntervals();
        _alerts.Configure(settings.Alerts);
        ConfigureIncidents(settings);
        return _modules.Apply(settings.Modules);
    }

    /// <summary>
    /// Sampling, history, process and hang polling intervals for the current settings, interactivity and budget.
    /// Caller holds the lock.
    /// </summary>
    private void ApplyIntervals()
    {
        var interval = SamplingInterval(_settings, _interactive);
        if (!_interactive && _governor is not null)
        {
            interval = _governor.BackgroundInterval(interval);
        }

        _engine.Interval = interval;
        if (_history is not null)
        {
            // In the background, tiers finer than the sampling interval would get one bucket in many: not written.
            _history.MinimumResolution = _interactive ? TimeSpan.Zero : interval;
        }

        UpdateProcessTracker();
        if (_ready.IsSet)
        {
            _incidents.SetInteractive(_interactive);
        }
    }

    private List<string> RestartMessages(HelmSettings settings) =>
        [.. RestartRequired(settings).Select(static r => "Takes effect after a restart: " + r)];

    /// <summary>Settings that differ from what the running session was built with and cannot change live.</summary>
    private List<string> RestartRequired(HelmSettings settings)
    {
        var restart = new List<string>();
        var now = settings.History;
        var start = _historyAtStart;
        if (now.Enabled != start.Enabled)
        {
            restart.Add("history.enabled");
        }

        if (now.Tier0ResolutionSeconds != start.Tier0ResolutionSeconds || now.Tier0Buckets != start.Tier0Buckets ||
            now.Tier1ResolutionSeconds != start.Tier1ResolutionSeconds || now.Tier1Buckets != start.Tier1Buckets ||
            now.Tier2ResolutionSeconds != start.Tier2ResolutionSeconds || now.Tier2Buckets != start.Tier2Buckets)
        {
            restart.Add("history tiers (the history starts over with the new tiers)");
        }

        if (now.MaxDiskMegabytes != start.MaxDiskMegabytes)
        {
            restart.Add("history.max_disk_megabytes (the history starts over with the new size)");
        }

        if (!string.Equals(now.Directory, start.Directory, StringComparison.Ordinal))
        {
            restart.Add("history.directory");
        }

        if (now.ProcessHistoryMegabytes != start.ProcessHistoryMegabytes)
        {
            restart.Add("history.process_history_megabytes (the process history starts over with the new size)");
        }

        if (settings.Collection.RunMode != _runModeAtStart)
        {
            restart.Add("collection.run_mode (the in-app session always runs with the window)");
        }

        return restart;
    }

    /// <summary>Caller holds the lock.</summary>
    private void UpdateProcessTracker()
    {
        if (_processes is not { } processes)
        {
            UpdateNetworkActivity(TimeSpan.Zero);
            return;
        }

        var collection = _settings.Collection;
        var foreground = _processesVisible && _interactive;
        var background = TimeSpan.FromMilliseconds(collection.BackgroundProcessIntervalMilliseconds);
        if (_governor is not null && !_interactive)
        {
            // Over budget: the background process read (the largest cost) slows down with the sampling.
            background *= _governor.Factor;
        }

        // The network activity attributes sockets to applications (and reads per-process traffic) through the process
        // list: without fresh reads it could only put every connection under "system".
        var networkActivity = collection.NetworkActivity && _network is not null;
        processes.Enabled = _processesVisible || collection.PerProcessHistory || networkActivity;
        var interval = foreground ? TimeSpan.FromMilliseconds(collection.ProcessIntervalMilliseconds) : background;
        processes.Interval = interval;
        // Per-process GPU (a performance-counter query per read on Windows) only while a window shows a GPU column.
        processes.EnabledMetricFields = ProcessFields.Network |
            (foreground ? ProcessColumnFields.MetricFieldsFor(_settings.Display.ProcessColumns) : ProcessFields.None);
        _processHistory?.Configure(collection.PerProcessHistory, collection.PerProcessHistoryTopN,
            collection.PerProcessHistoryThresholdPercent, background: !foreground);

        if (_processOptions is { } options)
        {
            // Expensive fields only while a window shows them: the background reads stay cheap.
            options.EnabledExpensiveFields = foreground
                ? ProcessColumnFields.ExpensiveFieldsFor(_settings.Display.ProcessColumns) & options.ExpensiveFields
                : ProcessFields.None;
        }

        UpdateNetworkActivity(interval);
    }

    /// <summary>Starts, stops or re-times the network activity scans. Caller holds the lock.</summary>
    private void UpdateNetworkActivity(TimeSpan processInterval)
    {
        if (_network is not { } network || _networkTimer is not { } timer)
        {
            return;
        }

        // Rates of a process list older than a few of its reads are not current any more (no process list: none).
        network.MaxProcessAge = (processInterval * 2.5) + TimeSpan.FromSeconds(5);
        var collection = _settings.Collection;
        var period = Timeout.InfiniteTimeSpan;
        if (collection.NetworkActivity && _disposed == 0)
        {
            var background = TimeSpan.FromMilliseconds(collection.NetworkActivityIntervalMilliseconds);
            period = _interactive
                ? (background < InteractiveNetworkInterval ? background : InteractiveNetworkInterval)
                : _governor is not null ? background * _governor.Factor : background;
        }

        if (period == _networkPeriod)
        {
            return;
        }

        if (period != Timeout.InfiniteTimeSpan)
        {
            // Traffic between two scans is filled into the finest buckets up to this gap (scans are 30 s apart in the
            // background, more with the governor); a longer pause stays a gap.
            var gap = period * 3;
            network.MaxScanGap = gap > TimeSpan.FromMinutes(5) ? gap : TimeSpan.FromMinutes(5);
        }

        // The first scan soon after the start or a change, so a view has connections to show at once.
        var first = _networkPeriod == Timeout.InfiniteTimeSpan && period != Timeout.InfiniteTimeSpan
            ? TimeSpan.FromMilliseconds(Math.Min(1000, period.TotalMilliseconds))
            : period;
        _networkPeriod = period;
        try
        {
            timer.Change(first, period);
        }
        catch (ObjectDisposedException)
        {
            // Disposing: no more scans.
        }
    }

    /// <returns>Null when saved (or there is no file); otherwise why it failed.</returns>
    private string? TrySave(HelmSettings settings)
    {
        if (_store is null)
        {
            return null;
        }

        try
        {
            _store.Save(settings);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The settings could not be saved to {_store.Path}: {ex.Message}";
        }
    }

    private static TimeSpan SamplingInterval(HelmSettings settings, bool interactive) => TimeSpan.FromMilliseconds(
        interactive ? settings.Collection.FastIntervalMilliseconds : settings.Collection.SlowIntervalMilliseconds);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>One budget check (thread pool, once a minute): CPU and memory against the settings.</summary>
    private void CheckBudget()
    {
        if (_governor is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CollectionSettings collection;
        lock (_lock)
        {
            collection = _settings.Collection;
        }

        var cpu = _self.CpuPercentOfOneCore();
        var (privateBytes, _) = _self.Memory();
        if (_governor.Check(cpu, privateBytes, collection.CpuBudgetPercent, collection.MemoryBudgetMegabytes,
                TimeSpan.FromMilliseconds(collection.SlowIntervalMilliseconds)))
        {
            lock (_lock)
            {
                if (_disposed == 0)
                {
                    ApplyIntervals();
                }
            }
        }
    }

    /// <summary>
    /// Feeds the CPU time ring on the sampling thread, so the one-minute average needs no timer, and queues the
    /// budget check when one is due (without allocating: the work item is cached).
    /// </summary>
    private sealed class SelfAccountingSink(LocalSession session) : ISampleSink
    {
        public void OnSample(in SampleFrame frame)
        {
            session._self.Record();
            if (session._budgetCheck is { } check && session._governor!.IsCheckDue)
            {
                check.Queue();
            }
        }
    }

    /// <summary>The budget check as a reusable thread-pool work item, queued at most once at a time.</summary>
    private sealed class BudgetCheck(LocalSession session) : IThreadPoolWorkItem
    {
        private int _queued;

        public void Queue()
        {
            if (Interlocked.Exchange(ref _queued, 1) == 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
        }

        public void Execute()
        {
            try
            {
                session.CheckBudget();
            }
            finally
            {
                Volatile.Write(ref _queued, 0);
            }
        }
    }

    /// <summary>The platform in place of one that failed to start: no sensors, and a diagnostic that says why.</summary>
    private sealed class FailedBackend(string reason) : IPlatformBackend
    {
        public string Name { get; } = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

        public void Configure(PlatformBuilder builder) => builder.AddDiagnostic(reason);
    }
}
