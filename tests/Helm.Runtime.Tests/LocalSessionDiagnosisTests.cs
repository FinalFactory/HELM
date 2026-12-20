using Helm.Core.Diagnosis;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

/// <summary>System lists, incidents and the files next to the history, through a real <see cref="LocalSession"/>.</summary>
public sealed class LocalSessionDiagnosisTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeSystemLists _lists = new();
    private readonly FakeHangDetector _hangs = new();
    private FakeProvider? _cpu;

    public void Dispose() => _dir.Dispose();

    private PlatformServices CreateServices(bool withSystemFeatures) => new FakeBackend(builder =>
    {
        builder.AddFeature<IProcessSource>(new FakeProcessSource());
        if (withSystemFeatures)
        {
            builder.AddFeature<IServiceList>(_lists);
            builder.AddFeature<IServiceControl>(_lists);
            builder.AddFeature<IStartupItems>(_lists);
            builder.AddFeature<IUserSessions>(_lists);
            builder.AddFeature<IHangDetector>(_hangs);
        }

        builder.AddModule(new ModuleInfo("base", "Base", "Always there."), () =>
        {
            var provider = new FakeProvider("base", "cpu", "utilization");
            provider.Roles[0] = SensorRole.CpuTotalUtilization;
            provider.Set(0, 42);
            _cpu = provider;
            return provider;
        });
    }).Build();

    private static HelmSettings FastSettings()
    {
        var settings = new HelmSettings();
        settings.Collection.FastIntervalMilliseconds = 50;
        settings.Collection.SlowIntervalMilliseconds = 3_600_000;
        settings.Collection.ProcessIntervalMilliseconds = 50;
        settings.History.MaxDiskMegabytes = 1;
        settings.History.ProcessHistoryMegabytes = 1;
        return settings;
    }

    private LocalSession Start(HelmSettings? settings = null, bool withSystemFeatures = true, bool inMemory = false)
    {
        var path = _dir.File("settings.toml");
        using (var store = new SettingsStore(path))
        {
            store.Save(settings ?? FastSettings());
        }

        return LocalSession.Start(new LocalSessionOptions
        {
            SettingsPath = path,
            HistoryPath = _dir.File("history.bin"),
            InMemory = inMemory,
            Services = () => CreateServices(withSystemFeatures),
        });
    }

    [Fact]
    public void System_lists_come_from_the_platform_features()
    {
        using var session = Start();
        IHelmSession view = session;

        Assert.Equal("sshd", Assert.Single(view.GetServices()!).Name);
        Assert.Equal("Discord", Assert.Single(view.GetStartupItems()!).Name);
        Assert.Equal("alice", Assert.Single(view.GetUserSessions()!).UserName);
        Assert.True(view.CanControlServices);
        Assert.True(view.TryControlService("sshd", start: false, out var failure));
        Assert.Null(failure);
        Assert.False(view.TryControlService("locked", start: true, out failure));
        Assert.Equal("Access is denied.", failure);
        Assert.Equal(["stop sshd", "start locked"], _lists.Calls);
    }

    [Fact]
    public void Without_platform_features_lists_are_null_and_control_explains_why()
    {
        using var session = Start(withSystemFeatures: false);
        IHelmSession view = session;

        Assert.Null(view.GetServices());
        Assert.Null(view.GetStartupItems());
        Assert.Null(view.GetUserSessions());
        Assert.False(view.CanControlServices);
        Assert.False(view.TryControlService("sshd", true, out var failure));
        Assert.Equal("Services cannot be controlled on this platform.", failure);
    }

    [Fact]
    public void Mark_slow_now_records_an_incident_that_survives_a_restart()
    {
        Incident marked;
        using (var session = Start())
        {
            var raised = new List<Incident>();
            ((IHelmSession)session).IncidentRecorded += raised.Add;
            Wait.Until(() => session.GetStatistics().TickCount >= 5, "ticks");

            marked = ((IHelmSession)session).MarkSlowNow()!;

            Assert.Equal(IncidentKind.UserMarked, marked.Kind);
            Assert.Same(marked, Assert.Single(session.Incidents));
            Assert.Same(marked, Assert.Single(raised));
            Assert.True(session.GetResourceUsage().HistoryFileBytes > 0);
        }

        Assert.True(File.Exists(_dir.File("incidents.bin")));
        using var restarted = Start();
        var loaded = Assert.Single(restarted.Incidents);
        Assert.Equal(marked.Id, loaded.Id);
        Assert.Equal(marked.Summary, loaded.Summary);
    }

    [Fact]
    public void In_memory_sessions_write_no_incident_file()
    {
        using (var session = Start(inMemory: true))
        {
            Wait.Until(() => session.GetStatistics().TickCount >= 2, "ticks");
            session.MarkSlowNow();
        }

        Assert.False(File.Exists(_dir.File("incidents.bin")));
    }

    [Fact]
    public void An_alert_that_starts_is_an_incident()
    {
        var settings = FastSettings();
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "cpu", Name = "CPU busy", Sensor = "cpu/utilization", Threshold = 40, DurationSeconds = 0,
            Severity = AlertSeverity.Critical,
        });
        using var session = Start(settings);

        Wait.Until(() => session.Incidents.Count > 0, "alert incident");

        var incident = session.Incidents[0];
        Assert.Equal(IncidentKind.Alert, incident.Kind);
        Assert.Equal("Alert \"CPU busy\" started: base utilization was 42.0 %.", incident.Summary);
        Assert.Equal(AlertSeverity.Critical, Assert.Single(session.Alerts).Severity);
    }

    [Fact]
    public void A_hung_window_becomes_an_incident_and_tracing_off_stops_watching()
    {
        var settings = FastSettings();
        settings.Diagnosis.HangThresholdMilliseconds = 100;
        using var session = Start(settings);

        _hangs.Set(new HungWindow(77, "notepad", "Untitled"));
        Wait.Until(() => _hangs.Calls > 3, "hang polls");
        Thread.Sleep(300);
        _hangs.Set();
        Wait.Until(() => session.Incidents.Any(static i => i.Kind == IncidentKind.Hang), "hang incident");
        var hang = session.Incidents.First(static i => i.Kind == IncidentKind.Hang);
        Assert.StartsWith("notepad (\"Untitled\") did not respond for ", hang.Summary, StringComparison.Ordinal);
        Assert.True(hang.Duration >= TimeSpan.FromMilliseconds(250), hang.Duration.ToString());

        var off = session.Settings;
        off.Diagnosis.Tracing = TracingMode.Off;
        Assert.True(session.ApplySettings(off).Succeeded);
        var calls = _hangs.Calls;
        Thread.Sleep(600);
        Assert.Equal(calls, _hangs.Calls);
        Assert.Contains("Hung windows are not watched because diagnosis tracing is off.",
            session.MarkSlowNow()!.Limitations);
    }

    [Fact]
    public void Process_history_size_comes_from_the_settings_and_changing_it_needs_a_restart()
    {
        var settings = FastSettings();
        settings.History.ProcessHistoryMegabytes = 2;
        using var session = Start(settings);
        Wait.Until(() => session.IsReady && File.Exists(_dir.File("process-history.bin")), "process history file");

        // Fixed-size: the cap rounded down to whole groups.
        Assert.InRange(new FileInfo(_dir.File("process-history.bin")).Length, (2L << 20) - (64 << 10), 2L << 20);
        var bigger = session.Settings;
        bigger.History.ProcessHistoryMegabytes = 4;
        var result = session.ApplySettings(bigger);
        Assert.Contains(result.RestartRequired, static r => r.StartsWith("history.process_history_megabytes", StringComparison.Ordinal));
    }

    private sealed class FakeSystemLists : IServiceList, IServiceControl, IStartupItems, IUserSessions
    {
        public List<string> Calls { get; } = [];

        public IReadOnlyList<ServiceInfo> GetServices() =>
            [new ServiceInfo("sshd", "OpenSSH", null, ServiceState.Running, ServiceStartMode.Automatic, 812, "root", "/usr/sbin/sshd")];

        public bool TryStart(string name, out string? failure) => Control("start", name, out failure);

        public bool TryStop(string name, out string? failure) => Control("stop", name, out failure);

        public IReadOnlyList<StartupItem> GetStartupItems() =>
            [new StartupItem("Discord", "discord.exe --start-minimized", @"HKCU\...\Run", StartupScope.User, true)];

        public IReadOnlyList<UserSession> GetSessions() =>
            [new UserSession("alice", "HOST", 1, "Active", "Console", null)];

        private bool Control(string action, string name, out string? failure)
        {
            Calls.Add(action + " " + name);
            failure = name == "locked" ? "Access is denied." : null;
            return failure is null;
        }
    }

    private sealed class FakeHangDetector : IHangDetector
    {
        private readonly Lock _lock = new();
        private HungWindow[] _hung = [];
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Set(params HungWindow[] hung)
        {
            lock (_lock)
            {
                _hung = hung;
            }
        }

        public void FindHungWindows(List<HungWindow> hung)
        {
            Interlocked.Increment(ref _calls);
            hung.Clear();
            lock (_lock)
            {
                hung.AddRange(_hung);
            }
        }
    }
}
