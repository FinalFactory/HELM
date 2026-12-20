using Avalonia;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>What the fake machine of the page tests has.</summary>
internal sealed class PageFakeOptions
{
    public bool Interfaces { get; init; } = true;
    public bool Disks { get; init; } = true;
    public bool Pressure { get; init; } = true;
    public bool DiskTemperature { get; init; } = true;

    /// <summary>A platform-specific sensor on the network component (shown as a tile).</summary>
    public bool NetworkExtra { get; init; }

    /// <summary>An on-demand (high cost) sensor on the first interface.</summary>
    public bool OnDemandSensor { get; init; }

    public HelmSettings? Settings { get; init; }
    public IProcessControl? ProcessControl { get; init; }
    public IProcessHistory? ProcessHistory { get; init; }

    /// <summary>The OS firewall as the session reports it; null: no firewall access (the default).</summary>
    public Helm.Core.Network.FirewallInfo? Firewall { get; init; }

    /// <summary>The failure a firewall change reports; null: it succeeds.</summary>
    public string? FirewallFailure { get; init; }
}

/// <summary>
/// An <see cref="IHelmSession"/> for the Processes, Network and Storage pages: CPU and memory totals plus
/// network interfaces, disks (one with an NVMe temperature) and Linux PSI I/O pressure, all through the real
/// <see cref="SensorSampler"/>; processes, process control and per-process history set by the test.
/// </summary>
internal sealed class PageFakeSession : IHelmSession
{
    private readonly SensorSampler _sampler;
    private readonly PageFakeOptions _options;
    private readonly SensorSnapshotStore _store = new();
    private readonly Lock _settingsLock = new();
    private HelmSettings _settings;
    private SensorSnapshot _latest;
    private ProcessSnapshot _processes = ProcessSnapshot.Empty;
    private int _openRequests;

    public PageFakeSession(PageFakeOptions? options = null)
    {
        options ??= new PageFakeOptions();
        _options = options;
        Time = new ManualTimeProvider(TestData.Start);
        _settings = options.Settings?.Clone() ?? new HelmSettings();
        var signals = new SyntheticSignals(Time.GetUtcNow());
        var devices = new PageDeviceProvider(signals, Time, options);
        _sampler = new SensorSampler([devices], null, Time);
        _sampler.AddSink(_store);
        History = new SyntheticHistory(signals, Time, devices.Sensors);
        ProcessControl = options.ProcessControl;
        ProcessHistory = options.ProcessHistory ?? EmptyProcessHistory.Instance;
        Host = new FakeHost();
        _latest = _store.Capture();
        Tick();
    }

    public ManualTimeProvider Time { get; }

    /// <summary>Programs blocked through <see cref="TryBlockProgram"/>, with the direction.</summary>
    public List<(string Program, Helm.Core.Network.FirewallDirection Direction)> Blocked { get; } = [];

    public Helm.Core.Network.FirewallInfo? GetFirewall() => _options.Firewall;

    public bool TryBlockProgram(string program, Helm.Core.Network.FirewallDirection direction, out string? failure)
    {
        lock (Blocked)
        {
            Blocked.Add((program, direction));
        }

        failure = _options.FirewallFailure;
        return failure is null;
    }

    public string PlatformName => "linux";

    public IHostInfo? Host { get; }

    public CollectorInfo Collector { get; } = new(CollectorKind.Demo, false, "test");

    public SensorSnapshot Latest => Volatile.Read(ref _latest);

    public event Action? SampleArrived;

    public IHistoryReader History { get; }

    public ProcessSnapshot Processes => Volatile.Read(ref _processes);

    public event Action? ProcessesUpdated;

    public IProcessHistory ProcessHistory { get; set; }

    public bool ProcessesVisible { get; set; }

    public IProcessControl? ProcessControl { get; set; }

    public IReadOnlyList<string> Diagnostics { get; } = [];

    public IReadOnlyList<ModuleState> Modules { get; } = [];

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

    public IReadOnlyList<AlertEvent> Alerts { get; } = [];

    public event Action<AlertEvent>? AlertChanged
    {
        add { }
        remove { }
    }

    /// <summary>How many times <see cref="ApplySettings"/> was called.</summary>
    public int SettingsApplied { get; private set; }

    /// <summary>On-demand sensor requests not yet disposed.</summary>
    public int OpenRequests => Volatile.Read(ref _openRequests);

    /// <summary>Advances the clock by a second and samples.</summary>
    public void Tick(int seconds = 1)
    {
        for (var i = 0; i < seconds; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            _sampler.SampleOnce();
            Volatile.Write(ref _latest, _store.Capture());
            SampleArrived?.Invoke();
        }
    }

    /// <summary>Replaces the process list and raises <see cref="ProcessesUpdated"/>.</summary>
    public void Publish(ProcessSnapshot snapshot)
    {
        Volatile.Write(ref _processes, snapshot);
        ProcessesUpdated?.Invoke();
    }

    public IDisposable RequestSensor(SensorId sensor)
    {
        Interlocked.Increment(ref _openRequests);
        return new Request(this, _sampler.Request(sensor));
    }

    public void SetInteractive(bool interactive)
    {
    }

    public void SampleNow() => Tick();

    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => _sampler.GetProviderStatuses();

    public SamplerStatistics GetStatistics() => _sampler.GetStatistics();

    public ResourceUsage GetResourceUsage() => new(double.NaN, 0, 0, 0, TimeSpan.Zero);

    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled) => new(false, []);

    public SettingsApplyResult ApplySettings(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_settingsLock)
        {
            _settings = settings.Clone();
        }

        SettingsApplied++;
        SettingsChanged?.Invoke();
        return new SettingsApplyResult([], []);
    }

    public void Dispose() => _sampler.Dispose();

    private sealed class Request(PageFakeSession owner, IDisposable inner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                inner.Dispose();
                Interlocked.Decrement(ref owner._openRequests);
            }
        }
    }

    private sealed class FakeHost : IHostInfo
    {
        public string HostName => "testbox";
        public string OsName => "Linux";
        public string OsVersion => "6.9";
        public DateTimeOffset? BootTime => TestData.Start - TimeSpan.FromHours(5);
    }
}

/// <summary>Network interfaces, disks and PSI pressure, declared like the real providers declare them.</summary>
internal sealed class PageDeviceProvider : ISensorProvider
{
    public static readonly ComponentId Ethernet = ComponentIds.NetworkInterface("eth0");
    public static readonly ComponentId Wireless = ComponentIds.NetworkInterface("wlan0");
    public static readonly ComponentId Loopback = ComponentIds.NetworkInterface("lo");
    public static readonly ComponentId Nvme = ComponentIds.Disk("nvme0n1");
    public static readonly ComponentId Hdd = ComponentIds.Disk("sda");

    private readonly SyntheticSignals _signals;
    private readonly TimeProvider _time;
    private readonly PageFakeOptions _options;
    private SensorHandle[] _handles = [];

    public PageDeviceProvider(SyntheticSignals signals, TimeProvider time, PageFakeOptions options)
    {
        _signals = signals;
        _time = time;
        _options = options;
        Sensors = CreateSensors(options).ToArray();
    }

    public string Name => "devices";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public IReadOnlyList<SyntheticSensor> Sensors { get; }

    public void Discover(ISensorRegistrar registrar)
    {
        registrar.AddComponent(new ComponentInfo(ComponentIds.Cpu, ComponentKind.Cpu, "AMD Ryzen 9 9950X3D",
            ComponentIds.System));
        registrar.AddComponent(new ComponentInfo(ComponentIds.Memory, ComponentKind.Memory, "Memory",
            ComponentIds.System));
        registrar.AddComponent(new ComponentInfo(ComponentIds.Network, ComponentKind.Network, "Network",
            ComponentIds.System));
        registrar.AddComponent(new ComponentInfo(ComponentIds.Storage, ComponentKind.Storage, "Storage",
            ComponentIds.System));
        if (_options.Interfaces)
        {
            registrar.AddComponent(new ComponentInfo(Ethernet, ComponentKind.NetworkInterface, "Ethernet",
                ComponentIds.Network, new Dictionary<string, string>
                {
                    [ComponentProperties.Key] = "eth0",
                    [ComponentProperties.InterfaceKind] = "Ethernet",
                    [ComponentProperties.Description] = "Intel(R) Ethernet Controller I226-V",
                }));
            registrar.AddComponent(new ComponentInfo(Wireless, ComponentKind.NetworkInterface, "Wi-Fi",
                ComponentIds.Network, new Dictionary<string, string>
                {
                    [ComponentProperties.Key] = "wlan0",
                    [ComponentProperties.InterfaceKind] = "Wireless",
                }));
            registrar.AddComponent(new ComponentInfo(Loopback, ComponentKind.NetworkInterface, "Loopback",
                ComponentIds.Network, new Dictionary<string, string>
                {
                    [ComponentProperties.Key] = "lo",
                    [ComponentProperties.InterfaceKind] = "Loopback",
                }));
        }

        if (_options.Disks)
        {
            registrar.AddComponent(new ComponentInfo(Nvme, ComponentKind.Disk, "nvme0n1", ComponentIds.Storage,
                new Dictionary<string, string>
                {
                    [ComponentProperties.Key] = "nvme0n1",
                    [ComponentProperties.Model] = "Samsung SSD 990 PRO 2TB",
                    [ComponentProperties.CapacityBytes] = "2000398934016",
                }));
            registrar.AddComponent(new ComponentInfo(Hdd, ComponentKind.Disk, "sda", ComponentIds.Storage,
                new Dictionary<string, string>
                {
                    [ComponentProperties.Key] = "sda",
                    [ComponentProperties.Model] = "WDC WD80EFZZ-68BTXN0",
                    [ComponentProperties.CapacityBytes] = "8001563222016",
                }));
        }

        _handles = new SensorHandle[Sensors.Count];
        for (var i = 0; i < Sensors.Count; i++)
        {
            _handles[i] = registrar.AddSensor(Sensors[i].Info);
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        var age = _signals.AgeOf(_time.GetUtcNow());
        for (var i = 0; i < _handles.Length; i++)
        {
            writer.Set(_handles[i], Sensors[i].Signal(age));
        }

        return SampleStatus.Ok;
    }

    public void Dispose()
    {
    }

    private static IEnumerable<SyntheticSensor> CreateSensors(PageFakeOptions options)
    {
        yield return new(new(ComponentIds.Cpu, "utilization", "Total", SensorKind.Utilization,
            SensorRole.CpuTotalUtilization), SyntheticSignals.Cpu);
        yield return new(new(ComponentIds.Memory, "used", "Used", SensorKind.Data, SensorRole.MemoryUsed),
            static _ => 24.0 * 1024 * 1024 * 1024);
        yield return new(new(ComponentIds.Memory, "total", "Total", SensorKind.Data, SensorRole.MemoryTotal),
            static _ => 64.0 * 1024 * 1024 * 1024);
        yield return new(new(ComponentIds.Network, "receive", "Receive", SensorKind.DataRate,
            SensorRole.NetworkTotalReceiveRate), static t => SyntheticSignals.NetworkMbit(t) * 1e6 / 8 + 40_000);
        yield return new(new(ComponentIds.Network, "send", "Send", SensorKind.DataRate,
            SensorRole.NetworkTotalSendRate), static t => SyntheticSignals.NetworkUploadMbit(t) * 1e6 / 8 + 40_000);
        yield return new(new(ComponentIds.Storage, "read", "Read", SensorKind.DataRate, SensorRole.DiskTotalReadRate),
            static t => SyntheticSignals.DiskMegabytes(t) * 0.8e6);
        yield return new(new(ComponentIds.Storage, "write", "Write", SensorKind.DataRate,
            SensorRole.DiskTotalWriteRate),
            static t => SyntheticSignals.DiskMegabytes(t) * 0.3e6 + 2e6 * SyntheticSignals.Noise(t / 6, 9));

        if (options.Interfaces)
        {
            yield return new(new(Ethernet, "receive", "Receive", SensorKind.DataRate, SensorRole.NetworkReceiveRate),
                static t => SyntheticSignals.NetworkMbit(t) * 1e6 / 8);
            yield return new(new(Ethernet, "send", "Send", SensorKind.DataRate, SensorRole.NetworkSendRate),
                static t => SyntheticSignals.NetworkUploadMbit(t) * 1e6 / 8);
            yield return new(new(Ethernet, "receive-packets", "Packets received", SensorKind.Rate),
                static t => 900 + 400 * SyntheticSignals.Noise(t / 5, 3));
            yield return new(new(Ethernet, "link-speed", "Link speed", SensorKind.DataRate),
                static _ => 2.5e9 / 8);
            if (options.OnDemandSensor)
            {
                yield return new(new(Ethernet, "errors", "Errors", SensorKind.Rate, SensorRole.None, SensorCost.High),
                    static _ => 0);
            }

            // Wi-Fi: disconnected, no traffic and no link.
            yield return new(new(Wireless, "receive", "Receive", SensorKind.DataRate, SensorRole.NetworkReceiveRate),
                static _ => 0);
            yield return new(new(Wireless, "send", "Send", SensorKind.DataRate, SensorRole.NetworkSendRate),
                static _ => 0);
            yield return new(new(Wireless, "link-speed", "Link speed", SensorKind.DataRate),
                static _ => double.NaN);

            // Loopback: traffic, no link speed sensor at all.
            yield return new(new(Loopback, "receive", "Receive", SensorKind.DataRate, SensorRole.NetworkReceiveRate),
                static t => 40_000 + 10_000 * SyntheticSignals.Noise(t / 3, 5));
            yield return new(new(Loopback, "send", "Send", SensorKind.DataRate, SensorRole.NetworkSendRate),
                static t => 40_000 + 10_000 * SyntheticSignals.Noise(t / 3, 5));
        }

        if (options.NetworkExtra)
        {
            yield return new(new(ComponentIds.Network, "connections", "TCP connections", SensorKind.Count),
                static _ => 214);
        }

        if (options.Disks)
        {
            yield return new(new(Nvme, "read", "Read", SensorKind.DataRate, SensorRole.DiskReadRate),
                static t => SyntheticSignals.DiskMegabytes(t) * 0.8e6);
            yield return new(new(Nvme, "write", "Write", SensorKind.DataRate, SensorRole.DiskWriteRate),
                static t => SyntheticSignals.DiskMegabytes(t) * 0.3e6);
            yield return new(new(Nvme, "active", "Active time", SensorKind.Utilization, SensorRole.DiskActiveTime),
                static t => 12 + 20 * SyntheticSignals.Noise(t / 4, 7));
            yield return new(new(Nvme, "read-ops", "Read operations", SensorKind.Rate),
                static t => 300 + 200 * SyntheticSignals.Noise(t / 4, 8));
            if (options.DiskTemperature)
            {
                yield return new(new(Nvme, "temperature", "Composite", SensorKind.Temperature,
                    SensorRole.DiskTemperature), static _ => 47);
            }

            yield return new(new(Hdd, "read", "Read", SensorKind.DataRate, SensorRole.DiskReadRate),
                static _ => 0);
            yield return new(new(Hdd, "write", "Write", SensorKind.DataRate, SensorRole.DiskWriteRate),
                static t => 2e6 * SyntheticSignals.Noise(t / 6, 9));
            yield return new(new(Hdd, "active", "Active time", SensorKind.Utilization, SensorRole.DiskActiveTime),
                static t => 4 * SyntheticSignals.Noise(t / 6, 9));
        }

        if (options.Pressure)
        {
            yield return new(new(ComponentIds.Storage, "pressure/some", "Pressure (some)", SensorKind.Pressure),
                static t => 1.5 + 3 * SyntheticSignals.Noise(t / 10, 21));
            yield return new(new(ComponentIds.Storage, "pressure/full", "Pressure (full)", SensorKind.Pressure),
                static t => 0.4 + 1 * SyntheticSignals.Noise(t / 10, 22));
        }
    }
}

/// <summary>Records actions and answers with a fixed result.</summary>
internal sealed class ProcessesFakeControl : IProcessControl
{
    public bool Succeeds { get; set; } = true;

    public string? Failure { get; set; }

    public List<(int ProcessId, long StartTimeTicks)> Terminated { get; } = [];

    public List<(int ProcessId, ProcessPriority Priority)> Priorities { get; } = [];

    public bool TryTerminate(int processId, long startTimeTicks, out string? failure)
    {
        Terminated.Add((processId, startTimeTicks));
        failure = Succeeds ? null : Failure;
        return Succeeds;
    }

    public bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure)
    {
        Priorities.Add((processId, priority));
        failure = Succeeds ? null : Failure;
        return Succeeds;
    }
}

/// <summary>Per-process history with a smooth curve for the groups it knows.</summary>
internal sealed class ProcessesFakeHistory(DateTimeOffset now, params string[] groups) : IProcessHistory
{
    public List<string> ReadGroups { get; } = [];

    public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count) => [];

    public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
        TimeSpan resolution, Span<HistoryPoint> destination)
    {
        ReadGroups.Add(groupKey);
        if (!groups.Contains(groupKey))
        {
            return 0;
        }

        if (newest > now)
        {
            newest = now;
        }

        var step = resolution < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : resolution;
        var written = 0;
        for (var time = oldest; time <= newest && written < destination.Length; time += step)
        {
            var age = (now - time).TotalSeconds;
            var value = metric == ProcessMetric.Cpu
                ? 4 + 3 * Math.Sin(age / 900) + 2 * SyntheticSignals.Noise(age / 60, 31)
                : (1.2 + 0.3 * Math.Sin(age / 3000)) * 1024 * 1024 * 1024;
            destination[written++] = new HistoryPoint(time, value, value, value);
        }

        return written;
    }
}

/// <summary>A small, realistic process list: a tree under init/explorer with multi-process applications.</summary>
internal static class ProcessFixtures
{
    public const ProcessFields AllFields = ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.HandleCount | ProcessFields.IoBytes;

    private const double MiB = 1024 * 1024;

    public static readonly DateTimeOffset Time = TestData.Start + TimeSpan.FromSeconds(1);

    public static ProcessInfo Process(int pid, int parent, string name, double cpu, double privateMiB,
        TimeSpan age, string? path = null, string? user = "flo", int threads = 8, int handles = 120,
        double ioRead = 0, double ioWrite = 0, string? group = null, string? commandLine = null) =>
        new(pid, parent, (Time - age).UtcTicks, name, path ?? "/usr/bin/" + name, user,
            group ?? (path ?? "/usr/bin/" + name), cpu, (ulong)(privateMiB * 1.4 * MiB), (ulong)(privateMiB * MiB),
            threads, handles, ioRead, ioWrite, commandLine);

    public static ProcessInfo[] Processes() =>
    [
        Process(1, 0, "systemd", 0.1, 12, TimeSpan.FromDays(2), path: "/usr/lib/systemd/systemd", user: "root"),
        Process(410, 1, "sshd", 0, 4, TimeSpan.FromDays(2), path: "/usr/sbin/sshd", user: "root"),
        Process(900, 1, "plasmashell", 1.2, 420, TimeSpan.FromHours(5)),
        Process(1200, 900, "firefox", 6.6, 1800, TimeSpan.FromHours(3), threads: 120, handles: 900,
            ioRead: 120_000, ioWrite: 64_000),
        Process(1210, 1200, "firefox", 2.1, 600, TimeSpan.FromHours(3) - TimeSpan.FromSeconds(4), threads: 30),
        Process(1220, 1200, "firefox", 1.4, 450, TimeSpan.FromHours(2), threads: 28),
        Process(1300, 900, "rider", 3.2, 2600, TimeSpan.FromHours(4), path: "/opt/rider/bin/rider", threads: 90,
            ioRead: 2_000_000, ioWrite: 300_000),
        Process(1500, 1300, "dotnet", 18.4, 900, TimeSpan.FromMinutes(12), path: "/usr/share/dotnet/dotnet",
            threads: 44, ioWrite: 9_000_000, commandLine: "/usr/share/dotnet/dotnet build HELM.slnx -c Release"),
        Process(1600, 900, "konsole", 0.2, 80, TimeSpan.FromHours(1)),
        Process(1610, 1600, "bash", 0, 6, TimeSpan.FromHours(1), path: "/usr/bin/bash"),
        Process(1620, 1610, "htop", 0.4, 5, TimeSpan.FromSeconds(8), path: "/usr/bin/htop"),
        // Pid 2000's real parent exited and pid 2100 was reused by a later process: 2000 is a root, not its child.
        Process(2000, 2100, "orphan-worker", 0.3, 30, TimeSpan.FromHours(2)),
        Process(2100, 1, "late-daemon", 0.1, 20, TimeSpan.FromMinutes(30), user: "root"),
    ];

    public static ProcessSnapshot Snapshot(ProcessFields fields = AllFields) => new(Time, fields, Processes());

    public static ProcessSnapshot Without(int pid) =>
        new(Time + TimeSpan.FromSeconds(2), AllFields, Processes().Where(p => p.ProcessId != pid).ToArray());
}

/// <summary>The real main window on the headless Skia renderer, navigated to one page.</summary>
internal sealed class PageWindow : IDisposable
{
    private readonly Helm.Runtime.IHelmSession _session;

    public PageWindow(Helm.Runtime.IHelmSession session, string page, double width = 1440, double height = 900)
    {
        _session = session;
        ViewModel = new Helm.App.ViewModels.MainViewModel(session);
        Window = new Helm.App.Views.MainWindow(ViewModel) { Width = width, Height = height };
        Window.Show();
        ViewModel.Navigate(page);
        Pump();
    }

    public PageFakeSession Session => (PageFakeSession)_session;

    public Helm.App.ViewModels.MainViewModel ViewModel { get; }

    public Helm.App.Views.MainWindow Window { get; }

    public T Page<T>()
        where T : class =>
        ViewModel.CurrentPage as T ?? throw new InvalidOperationException($"The current page is not a {typeof(T).Name}.");

    public T Find<T>(string name)
        where T : Avalonia.Controls.Control =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(Window).OfType<T>().FirstOrDefault(c => c.Name == name) ??
        throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");

    public IEnumerable<T> All<T>()
        where T : Avalonia.Visual =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(Window).OfType<T>();

    public void Click(Avalonia.Controls.Control control)
    {
        var center = control.TranslatePoint(
            new Avalonia.Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(Window, center);
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(Window, center, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(Window, center, Avalonia.Input.MouseButton.Left);
        Pump();
    }

    /// <summary>The control lies fully inside the window (nothing overflows the right or bottom edge).</summary>
    public bool Fits(Avalonia.Controls.Control control)
    {
        var bottomRight = control.TranslatePoint(new Avalonia.Point(control.Bounds.Width, control.Bounds.Height),
            Window)!.Value;
        return bottomRight.X <= Window.Width + 0.5 && bottomRight.Y <= Window.Height + 0.5;
    }

    public static void Pump()
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    public void Dispose()
    {
        Window.Close();
        ViewModel.Dispose();
        _session.Dispose();
    }
}

/// <summary>The demo's 412 processes with every field this platform would report.</summary>
internal static class ProcessesDemoList
{
    public static ProcessSnapshot Create(DateTimeOffset time)
    {
        var demo = SyntheticProcesses.Create(time, 42, 0);
        return new ProcessSnapshot(time, ProcessFixtures.AllFields, demo.Processes
            .Select(p => p with
            {
                PrivateBytes = (ulong)(p.WorkingSetBytes * 0.7),
                HandleCount = 40 + p.ThreadCount * 7,
                IoReadRate = p.CpuPercent * 52_000,
                IoWriteRate = p.CpuPercent * 9_000,
                UserName = p.ProcessId < 2000 ? "flo" : "root",
            })
            .Concat(ProcessFixtures.Processes().Where(p => p.ProcessId is >= 1600 and < 2000))
            .ToArray());
    }
}
