using System.Globalization;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Tests;

/// <summary>A clock that only moves when told to.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset _now = start;
    private long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _timestamp;
        }
    }

    public void Advance(TimeSpan delta)
    {
        lock (_lock)
        {
            _now += delta;
            _timestamp += delta.Ticks;
        }
    }
}

/// <summary>
/// Sensors whose values and topology the test controls: a CPU with a few cores (roles, per-instance roles), a
/// component with properties, an on-demand sensor, and an optional extra device for topology changes.
/// </summary>
internal sealed class TestProvider(string name = "test.cpu") : ISensorProvider
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, double> _values = [];
    private readonly List<(SensorInfo Info, SensorHandle Handle)> _sensors = [];
    private bool _withExtraDevice;
    private bool _topologyChanged;

    public static readonly ComponentId Gpu = new("gpu/pci-0000:01:00.0");

    public string Name { get; } = name;

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public static SensorId Total => SensorId.Create(ComponentIds.Cpu, "utilization");

    public static SensorId Core(int index) =>
        SensorId.Create(ComponentIds.CpuPackage(0), string.Create(CultureInfo.InvariantCulture, $"core/{index}/utilization"));

    public static SensorId GpuPower => SensorId.Create(Gpu, "power");

    public static SensorId OnDemand => SensorId.Create(Gpu, "fan/0");

    public static SensorId Extra => SensorId.Create(new ComponentId("storage/disk9"), "read");

    public void Set(SensorId id, double value)
    {
        lock (_lock)
        {
            _values[id.Value] = value;
        }
    }

    /// <summary>Adds or removes a disk; the next sample reports a topology change.</summary>
    public void SetExtraDevice(bool present)
    {
        lock (_lock)
        {
            _withExtraDevice = present;
            _topologyChanged = true;
        }
    }

    public void Discover(ISensorRegistrar registrar)
    {
        lock (_lock)
        {
            _sensors.Clear();
            registrar.AddComponent(new ComponentInfo(ComponentIds.System, ComponentKind.System, "test-host"));
            registrar.AddComponent(new ComponentInfo(ComponentIds.Cpu, ComponentKind.Cpu, "CPU", ComponentIds.System,
                new Dictionary<string, string> { [ComponentProperties.LogicalProcessors] = "4" }));
            registrar.AddComponent(new ComponentInfo(ComponentIds.CpuPackage(0), ComponentKind.CpuPackage, "Test CPU 9000",
                ComponentIds.Cpu, new Dictionary<string, string> { [ComponentProperties.Vendor] = "Test", ["empty"] = "" }));
            registrar.AddComponent(new ComponentInfo(Gpu, ComponentKind.Gpu, "Test GPU", ComponentIds.System));
            Add(registrar, new SensorInfo(ComponentIds.Cpu, "utilization", "Total", SensorKind.Utilization,
                SensorRole.CpuTotalUtilization));
            for (var i = 0; i < 4; i++)
            {
                Add(registrar, new SensorInfo(ComponentIds.CpuPackage(0),
                    string.Create(CultureInfo.InvariantCulture, $"core/{i}/utilization"),
                    string.Create(CultureInfo.InvariantCulture, $"Core {i}"), SensorKind.Utilization,
                    SensorRole.CpuCoreUtilization));
            }

            Add(registrar, new SensorInfo(Gpu, "power", "Power", SensorKind.Power, SensorRole.None, SensorCost.Medium));
            Add(registrar, new SensorInfo(Gpu, "fan/0", "Fan", SensorKind.FanSpeed, SensorRole.None, SensorCost.High));
            if (_withExtraDevice)
            {
                registrar.AddComponent(new ComponentInfo(new ComponentId("storage/disk9"), ComponentKind.Disk, "Disk 9"));
                Add(registrar, new SensorInfo(new ComponentId("storage/disk9"), "read", "Read", SensorKind.DataRate));
            }
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        lock (_lock)
        {
            if (_topologyChanged)
            {
                _topologyChanged = false;
                return SampleStatus.TopologyChanged;
            }

            foreach (var (info, handle) in _sensors)
            {
                var id = SensorId.Create(info.Component, info.Key);
                writer.Set(handle, _values.TryGetValue(id.Value, out var value) ? value : double.NaN);
            }
        }

        return SampleStatus.Ok;
    }

    public void Dispose()
    {
    }

    private void Add(ISensorRegistrar registrar, SensorInfo info) => _sensors.Add((info, registrar.AddSensor(info)));
}

/// <summary>Second provider, so the mirror must reproduce provider names and order.</summary>
internal sealed class MemoryProvider : ISensorProvider
{
    private SensorHandle _used;

    public string Name => "test.memory";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public static SensorId Used => SensorId.Create(ComponentIds.Memory, "used");

    public double Value { get; set; } = 8L << 30;

    public void Discover(ISensorRegistrar registrar)
    {
        registrar.AddComponent(new ComponentInfo(ComponentIds.Memory, ComponentKind.Memory, "Memory", ComponentIds.System));
        _used = registrar.AddSensor(new SensorInfo(ComponentIds.Memory, "used", "Used", SensorKind.Data, SensorRole.MemoryUsed));
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        writer.Set(_used, Value);
        return SampleStatus.Ok;
    }

    public void Dispose()
    {
    }
}

internal sealed class TestHost : IHostInfo
{
    public string HostName => "test-host";
    public string OsName => "TestOS 1";
    public string OsVersion => "1.2.3";
    public DateTimeOffset? BootTime { get; } = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);
}

internal sealed class TestProcessControl : IProcessControl
{
    public List<string> Calls { get; } = [];

    public bool TryTerminate(int processId, long startTimeTicks, out string? failure)
    {
        lock (Calls)
        {
            Calls.Add(string.Create(CultureInfo.InvariantCulture, $"terminate {processId} {startTimeTicks}"));
        }

        failure = processId == 4 ? "Access denied." : null;
        return processId != 4;
    }

    public bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure)
    {
        lock (Calls)
        {
            Calls.Add(string.Create(CultureInfo.InvariantCulture, $"priority {processId} {startTimeTicks} {priority}"));
        }

        failure = null;
        return true;
    }
}

internal sealed class TestProcessHistory : IProcessHistory
{
    public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count) =>
        [.. new[] { new ProcessHistoryEntry("c:/app/chrome.exe", "chrome", 12.5, 1e9), new ProcessHistoryEntry("svc", "svc", 1, double.NaN) }
            .Take(count)];

    public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        var count = Math.Min(3, destination.Length);
        for (var i = 0; i < count; i++)
        {
            destination[i] = new HistoryPoint(oldest + (resolution * i), i, i + 0.5, metric == ProcessMetric.Cpu ? i + 1 : 1e9);
        }

        return count;
    }
}

/// <summary>
/// An <see cref="IHelmSession"/> over a real sampler, snapshot store and in-memory history store, ticked by the
/// test. Records what the collector server asks of it.
/// </summary>
internal sealed class TestSession : IHelmSession
{
    private readonly Lock _lock = new();
    private readonly SensorSampler _sampler;
    private readonly SensorSnapshotStore _store = new();
    private readonly HistoryStore _history;
    private HelmSettings _settings = new();
    private ProcessSnapshot _processes = ProcessSnapshot.Empty;
    private List<AlertEvent> _alerts = [];
    private IReadOnlyList<ModuleState> _modules;
    private readonly Dictionary<SensorId, int> _requests = [];

    public static readonly IReadOnlyList<HistoryTier> Tiers =
    [
        new(TimeSpan.FromSeconds(1), 60),
        new(TimeSpan.FromSeconds(10), 60),
        new(TimeSpan.FromSeconds(60), 60),
    ];

    public TestSession(ManualClock clock, bool withHistory = true)
    {
        Clock = clock;
        Provider = new TestProvider();
        Memory = new MemoryProvider();
        _sampler = new SensorSampler([Provider, Memory], null, clock);
        _history = new HistoryStore(new HistoryStoreOptions
        {
            Tiers = withHistory ? Tiers : [new HistoryTier(TimeSpan.FromSeconds(1), 1)],
            MaxFileBytes = 1 << 20,
            TimeProvider = clock,
        });
        HistoryEnabled = withHistory;
        if (withHistory)
        {
            _sampler.AddSink(_history);
        }

        _sampler.AddSink(_store);
        _modules =
        [
            new ModuleState(new ModuleInfo("cpu", "CPU", "Processor load.", Cost: "~0.1 ms"), true, true, false, ["test.cpu"]),
            new ModuleState(new ModuleInfo("nvml", "NVIDIA", "NVML.", false, true), false, false, false, []),
        ];
    }

    public ManualClock Clock { get; }

    public TestProvider Provider { get; }

    public MemoryProvider Memory { get; }

    public HistoryStore Store => _history;

    public bool HistoryEnabled { get; }

    public TestProcessControl Control { get; } = new();

    public string PlatformName => "testos";

    public IHostInfo? Host { get; } = new TestHost();

    public CollectorInfo Collector { get; } = new(CollectorKind.InProcess, false, "in-process");

    public SensorSnapshot Latest => _store.Capture();

    public event Action? SampleArrived;

    public IHistoryReader History => HistoryEnabled ? _history : NoHistory.Instance;

    public ProcessSnapshot Processes => Volatile.Read(ref _processes);

    public event Action? ProcessesUpdated;

    public IProcessHistory ProcessHistory { get; } = new TestProcessHistory();

    public bool ProcessesVisible { get; set; }

    public IProcessControl? ProcessControl => Control;

    public bool Interactive { get; private set; }

    public int InteractiveCalls { get; private set; }

    public int SampleNowCalls { get; private set; }

    public IReadOnlyList<string> Diagnostics { get; set; } = ["test: no temperatures"];

    public IReadOnlyList<ModuleState> Modules => Volatile.Read(ref _modules);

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

    public IReadOnlyDictionary<string, bool>? LastModuleApply { get; private set; }

    /// <summary>Takes a sample at the current clock time and raises <see cref="SampleArrived"/>.</summary>
    public void Tick()
    {
        _sampler.SampleOnce();
        SampleArrived?.Invoke();
    }

    /// <summary>Ticks <paramref name="count"/> times, advancing the clock by <paramref name="step"/> before each.</summary>
    public void Run(int count, TimeSpan step, Func<int, double>? cpu = null)
    {
        for (var i = 0; i < count; i++)
        {
            Clock.Advance(step);
            if (cpu is not null)
            {
                Provider.Set(TestProvider.Total, cpu(i));
            }

            _sampler.SampleOnce();
        }

        SampleArrived?.Invoke();
    }

    public int RequestCount(SensorId sensor)
    {
        lock (_requests)
        {
            return _requests.GetValueOrDefault(sensor);
        }
    }

    public IDisposable RequestSensor(SensorId sensor)
    {
        lock (_requests)
        {
            _requests[sensor] = _requests.GetValueOrDefault(sensor) + 1;
        }

        var inner = _sampler.Request(sensor);
        return new Release(() =>
        {
            inner.Dispose();
            lock (_requests)
            {
                _requests[sensor]--;
            }
        });
    }

    public void SetInteractive(bool interactive)
    {
        Interactive = interactive;
        InteractiveCalls++;
    }

    public void SampleNow() => SampleNowCalls++;

    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => _sampler.GetProviderStatuses();

    public SamplerStatistics GetStatistics() => _sampler.GetStatistics();

    public ResourceUsage GetResourceUsage() => new(0.05, 12 << 20, 20 << 20, 1 << 20, TimeSpan.FromMilliseconds(3));

    /// <summary>False: ApplyModules changes the states without raising SettingsChanged (no push follows).</summary>
    public bool RaiseSettingsChangedOnApply { get; set; } = true;

    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled)
    {
        LastModuleApply = new Dictionary<string, bool>(enabled);
        Volatile.Write(ref _modules, [.. _modules.Select(m => enabled.TryGetValue(m.Info.Id, out var on)
            ? m with { Enabled = on, Loaded = on, RestartPending = !on && m.Info.RequiresRestartToUnload && m.Loaded }
            : m)]);
        if (RaiseSettingsChangedOnApply)
        {
            SettingsChanged?.Invoke();
        }

        return new ModuleApplyResult(false, ["applied"]);
    }

    public SettingsApplyResult ApplySettings(HelmSettings settings)
    {
        var errors = SettingsValidator.Validate(settings);
        if (errors.Count > 0)
        {
            return new SettingsApplyResult(errors, []);
        }

        lock (_lock)
        {
            _settings = settings.Clone();
        }

        SettingsChanged?.Invoke();
        return new SettingsApplyResult([], ["history.directory"]);
    }

    public void SetProcesses(ProcessSnapshot snapshot)
    {
        Volatile.Write(ref _processes, snapshot);
        ProcessesUpdated?.Invoke();
    }

    // ---- System lists and incidents (null / empty unless the test sets them) ------------------------------------

    public IReadOnlyList<ServiceInfo>? Services { get; set; }

    public IReadOnlyList<StartupItem>? StartupItemList { get; set; }

    public IReadOnlyList<UserSession>? UserSessionList { get; set; }

    public bool ServiceControl { get; set; }

    public List<string> ServiceCalls { get; } = [];

    public bool CanControlServices => ServiceControl;

    public IReadOnlyList<ServiceInfo>? GetServices() => Services;

    /// <summary>The service manager's message while <see cref="Services"/> is null because it failed.</summary>
    public string? ServicesUnavailableReason { get; set; }

    public IReadOnlyList<StartupItem>? GetStartupItems() => StartupItemList;

    public IReadOnlyList<UserSession>? GetUserSessions() => UserSessionList;

    public bool TryControlService(string name, bool start, out string? failure)
    {
        lock (ServiceCalls)
        {
            ServiceCalls.Add((start ? "start " : "stop ") + name);
        }

        failure = name == "locked" ? "Access is denied." : null;
        return failure is null;
    }

    // ---- Network and firewall (null / empty unless the test sets them) -------------------------------------------

    public IReadOnlyList<NetworkConnection>? ConnectionList { get; set; }

    public INetworkActivity Activity { get; set; } = EmptyNetworkActivity.Instance;

    public FirewallInfo? FirewallState { get; set; }

    public IReadOnlyList<FirewallRule>? FirewallRuleList { get; set; }

    public IReadOnlyList<BlockedConnection>? BlockedList { get; set; }

    public List<string> FirewallCalls { get; } = [];

    /// <summary>Released by the test to let slow calls (connections, firewall changes) return.</summary>
    public ManualResetEventSlim SlowCallsMayReturn { get; } = new(true);

    private int _connectionCallsWaiting;

    /// <summary>Calls of <see cref="GetConnections"/> in progress (waiting for <see cref="SlowCallsMayReturn"/>).</summary>
    public int ConnectionCallsWaiting => Volatile.Read(ref _connectionCallsWaiting);

    public IReadOnlyList<NetworkConnection>? GetConnections()
    {
        Interlocked.Increment(ref _connectionCallsWaiting);
        try
        {
            SlowCallsMayReturn.Wait(TimeSpan.FromSeconds(30));
            return ConnectionList;
        }
        finally
        {
            Interlocked.Decrement(ref _connectionCallsWaiting);
        }
    }

    public INetworkActivity NetworkActivity => Activity;

    public FirewallInfo? GetFirewall() => FirewallState;

    public IReadOnlyList<FirewallRule>? GetFirewallRules() => FirewallRuleList;

    public IReadOnlyList<BlockedConnection>? GetBlockedConnections(DateTimeOffset since)
    {
        lock (FirewallCalls)
        {
            FirewallCalls.Add("blocked since " + since.ToString("O", CultureInfo.InvariantCulture));
        }

        return BlockedList;
    }

    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        SlowCallsMayReturn.Wait(TimeSpan.FromSeconds(30));
        lock (FirewallCalls)
        {
            FirewallCalls.Add($"block {direction} {program}");
        }

        failure = program.EndsWith("denied.exe", StringComparison.Ordinal) ? "The requested operation requires elevation." : null;
        return failure is null;
    }

    public bool TryRemoveFirewallRule(string id, out string? failure)
    {
        lock (FirewallCalls)
        {
            FirewallCalls.Add("remove " + id);
        }

        failure = null;
        return true;
    }

    private Incident[] _incidents = [];

    public IReadOnlyList<Incident> Incidents => Volatile.Read(ref _incidents);

    public event Action<Incident>? IncidentRecorded;

    public Incident? MarkSlowNow()
    {
        var incident = new Incident(Guid.NewGuid(), Clock.GetUtcNow(), IncidentKind.UserMarked, TimeSpan.Zero,
            "You marked this moment as slow.", ["Disk 4 active time rose to 100.0 % (normal 3.0 %)."],
            ["Stack and wait analysis needs tracing, which is not available in this version."],
            [new ProcessHistoryEntry("c:/app/chrome.exe", "chrome", 12.5, 1e9)]);
        RecordIncident(incident);
        return incident;
    }

    public void RecordIncident(Incident incident)
    {
        Volatile.Write(ref _incidents, [incident, .. _incidents]);
        IncidentRecorded?.Invoke(incident);
    }

    public void RaiseAlert(AlertEvent alert)
    {
        lock (_lock)
        {
            _alerts = [alert, .. _alerts.Where(a => a.RuleId != alert.RuleId)];
        }

        AlertChanged?.Invoke(alert);
    }

    public void Dispose()
    {
        SlowCallsMayReturn.Set();
        _sampler.Dispose();
        _history.Dispose();
        (Activity as IDisposable)?.Dispose();
        SlowCallsMayReturn.Dispose();
    }

    private sealed class Release(Action release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                release();
            }
        }
    }

    private sealed class NoHistory : IHistoryReader
    {
        public static NoHistory Instance { get; } = new();

        public IReadOnlyList<HistoryTier> Tiers => [];

        public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
            Span<HistoryPoint> destination) => 0;

        public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor) => null;

        public bool Contains(SensorId sensor) => false;
    }
}

/// <summary>A unique short temp directory (socket paths are limited to ~100 bytes).</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helm-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class Wait
{
    /// <summary>Polls until <paramref name="condition"/> holds; fails the test after <paramref name="timeout"/>.</summary>
    public static void Until(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for " + what);
            }

            Thread.Sleep(10);
        }
    }
}
