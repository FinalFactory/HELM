using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

/// <summary>End-to-end: a real engine thread over fake platform services, with short intervals.</summary>
public sealed class LocalSessionTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly List<FakeProvider> _created = [];
    private readonly DisposableHostInfo _host = new();
    private readonly FakeProcessSource _processSource = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsPath => _dir.File("settings.toml");

    private PlatformServices CreateServices() => new FakeBackend(builder =>
    {
        builder.AddFeature<IHostInfo>(_host);
        builder.AddFeature<IProcessSource>(_processSource);
        builder.AddDiagnostic("fake backend: no temperatures");
        builder.AddModule(new ModuleInfo("vendor", "Vendor", "Native.", RequiresRestartToUnload: true),
            () => Track(new FakeProvider("vendor", "gpu", "load")));
        builder.AddModule(new ModuleInfo("base", "Base", "Always there."), () =>
        {
            var provider = Track(new FakeProvider("base", "cpu", "utilization"));
            provider.Roles[0] = SensorRole.CpuTotalUtilization;
            provider.Set(0, 42);
            return provider;
        });
    }).Build();

    private FakeProvider Track(FakeProvider provider)
    {
        lock (_created)
        {
            _created.Add(provider);
        }

        return provider;
    }

    private FakeProvider Provider(string name)
    {
        lock (_created)
        {
            return _created.Last(p => p.Name == name);
        }
    }

    /// <summary>Fast settings so a test sees many ticks in a short time.</summary>
    private static HelmSettings FastSettings()
    {
        var settings = new HelmSettings();
        settings.Collection.FastIntervalMilliseconds = 50;
        settings.Collection.SlowIntervalMilliseconds = 3_600_000;
        settings.Collection.ProcessIntervalMilliseconds = 50;
        settings.History.MaxDiskMegabytes = 1;
        return settings;
    }

    private LocalSession Start(HelmSettings? settings = null, bool inMemory = true, bool interactive = true)
    {
        using (var store = new SettingsStore(SettingsPath))
        {
            store.Save(settings ?? FastSettings());
        }

        return LocalSession.Start(new LocalSessionOptions
        {
            SettingsPath = SettingsPath,
            HistoryPath = _dir.File("history.bin"),
            InMemory = inMemory,
            Services = CreateServices,
            Interactive = interactive,
        });
    }

    private HelmSettings LoadFile()
    {
        using var store = new SettingsStore(SettingsPath);
        return store.Load();
    }

    [Fact]
    public void Values_arrive_and_SampleArrived_is_raised()
    {
        using var session = Start();
        var arrived = 0;
        session.SampleArrived += () => Interlocked.Increment(ref arrived);

        Wait.Until(() => Volatile.Read(ref arrived) >= 3, "three samples");

        var latest = session.Latest;
        Assert.Equal(42, latest.Get(new SensorId("cpu/utilization")).Raw);
        Assert.Equal(42, latest.Get(SensorRole.CpuTotalUtilization).Raw);
        Assert.Equal("fake", session.PlatformName);
        Assert.Same(_host, session.Host);
        Assert.Null(session.ProcessControl);
        Assert.Contains("fake backend: no temperatures", session.Diagnostics);
        Assert.All(session.GetProviderStatuses(), s => Assert.Equal(ProviderState.Active, s.State));
        Assert.True(session.GetStatistics().TickCount >= 3);
    }

    [Fact]
    public void History_fills()
    {
        using var session = Start();
        var cpu = new SensorId("cpu/utilization");

        Wait.Until(() => session.History.GetRange(cpu) is not null, "history of cpu/utilization");

        Assert.Equal(3, session.History.Tiers.Count);
        var range = session.History.GetRange(cpu)!.Value;
        var points = new HistoryPoint[32];
        var count = session.History.Read(cpu, range.Newest.AddSeconds(-10), range.Newest.AddSeconds(1),
            TimeSpan.FromSeconds(1), points);
        Assert.True(count >= 1);
        Assert.Contains(points[..count], p => p.Average == 42);
    }

    [Fact]
    public void History_file_is_written_when_not_in_memory()
    {
        long fileBytes;
        using (var session = Start(inMemory: false))
        {
            Wait.Until(() => session.History.Contains(new SensorId("cpu/utilization")), "history");
            fileBytes = (long)session.GetResourceUsage().HistoryFileBytes;
        }

        Assert.True(File.Exists(_dir.File("history.bin")));
        Assert.True(fileBytes > 0);
        // Sensor history, process history and incidents: everything HELM keeps on disk.
        string[] files = ["history.bin", "process-history.bin", "incidents.bin"];
        var onDisk = files.Select(_dir.File).Where(File.Exists).Sum(static f => new FileInfo(f).Length);
        Assert.True(File.Exists(_dir.File("process-history.bin")));
        Assert.Equal(fileBytes, onDisk);
    }

    [Fact]
    public void History_switched_off_gives_an_empty_reader()
    {
        var settings = FastSettings();
        settings.History.Enabled = false;
        using var session = Start(settings);

        Wait.Until(() => session.GetStatistics().TickCount >= 2, "ticks");

        Assert.Empty(session.History.Tiers);
        Assert.False(session.History.Contains(new SensorId("cpu/utilization")));
    }

    [Fact]
    public void Processes_appear_while_visible()
    {
        var settings = FastSettings();
        settings.Collection.PerProcessHistory = false;
        using var session = Start(settings);
        var updates = 0;
        session.ProcessesUpdated += () => Interlocked.Increment(ref updates);

        Wait.Until(() => session.GetStatistics().TickCount >= 3, "ticks");
        Assert.Equal(0, _processSource.Reads);
        Assert.Empty(session.Processes.Processes);

        session.ProcessesVisible = true;
        Wait.Until(() => Volatile.Read(ref updates) >= 2, "two process reads");

        Assert.True(session.ProcessesVisible);
        Assert.Equal([100, 101, 102], session.Processes.Processes.Select(p => p.ProcessId).Order());
        Assert.Equal("proc101", session.Processes.Processes.Single(p => p.ProcessId == 101).Name);
    }

    [Fact]
    public void Background_process_reads_follow_the_slow_interval()
    {
        // Per-process history on, list not visible: read at the slow interval (1 h here), so once at start.
        using var session = Start();

        Wait.Until(() => session.GetStatistics().TickCount >= 10, "ticks");

        Assert.Equal(1, _processSource.Reads);
    }

    [Fact]
    public void Interactive_and_background_switch_the_sampling_interval()
    {
        using var session = Start(interactive: false);
        Wait.Until(() => session.GetStatistics().TickCount >= 1, "first tick");
        Thread.Sleep(300);
        Assert.Equal(1, session.GetStatistics().TickCount);

        session.SetInteractive(true);
        Wait.Until(() => session.GetStatistics().TickCount >= 5, "fast ticks");

        session.SetInteractive(false);
        Thread.Sleep(150);
        var stopped = session.GetStatistics().TickCount;
        Thread.Sleep(400);
        Assert.Equal(stopped, session.GetStatistics().TickCount);
    }

    [Fact]
    public void SampleNow_takes_a_sample_in_background_mode()
    {
        using var session = Start(interactive: false);
        Wait.Until(() => session.GetStatistics().TickCount >= 1, "first tick");

        session.SampleNow();

        Wait.Until(() => session.GetStatistics().TickCount >= 2, "on-demand tick");
    }

    [Fact]
    public void ApplyModules_swaps_providers_persists_and_recommends_a_restart()
    {
        using var session = Start();
        var changed = 0;
        session.SettingsChanged += () => Interlocked.Increment(ref changed);
        Wait.Until(() => session.Latest.Catalog.TryGetSensor(new SensorId("gpu/load"), out _), "vendor sensor");
        Assert.True(session.Modules.Single(m => m.Info.Id == "vendor").Loaded);

        var result = session.ApplyModules(new Dictionary<string, bool> { ["vendor"] = false });

        Assert.True(result.RestartRecommended);
        Assert.Equal(1, changed);
        Wait.Until(() => !session.Latest.Catalog.TryGetSensor(new SensorId("gpu/load"), out _), "vendor removed");
        Wait.Until(() => Provider("vendor").DisposeCount == 1, "vendor provider disposed");
        var vendor = session.Modules.Single(m => m.Info.Id == "vendor");
        Assert.False(vendor.Enabled);
        Assert.True(vendor.RestartPending);
        Assert.False(session.Settings.Modules.Enabled["vendor"]);
        Assert.False(LoadFile().Modules.Enabled["vendor"]);
    }

    [Fact]
    public void ApplySettings_rejects_invalid_settings_and_changes_nothing()
    {
        using var session = Start();
        var before = File.ReadAllText(SettingsPath);
        var invalid = session.Settings;
        invalid.Collection.FastIntervalMilliseconds = 1;
        invalid.Display.Accent = "nope";

        var result = session.ApplySettings(invalid);

        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(50, session.Settings.Collection.FastIntervalMilliseconds);
        Assert.Equal(before, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void ApplySettings_applies_live_saves_and_reports_restart_settings()
    {
        using var session = Start();
        var changed = 0;
        session.SettingsChanged += () => Interlocked.Increment(ref changed);
        var next = session.Settings;
        next.Display.Accent = "#123456";
        next.History.Tier0Buckets = 60;
        next.Alerts.Rules.Add(new AlertRule
        {
            Id = "cpu", Name = "CPU", Sensor = "role:CpuTotalUtilization", Threshold = 40, DurationSeconds = 0,
        });

        var result = session.ApplySettings(next);

        Assert.True(result.Succeeded);
        Assert.Contains(result.RestartRequired, r => r.Contains("tiers", StringComparison.Ordinal));
        Assert.Equal(1, changed);
        Assert.Equal("#123456", session.Settings.Display.Accent);
        Assert.Equal("#123456", LoadFile().Display.Accent);
        // The running history keeps its tiers until restart.
        Assert.Equal(600, session.History.Tiers[0].Capacity);
        // Alerts apply live.
        Wait.Until(() => session.Alerts.Count == 1, "alert");
        Assert.True(session.Alerts[0].IsActive);
    }

    [Fact]
    public void ApplySettings_switching_off_a_loaded_native_module_reports_the_restart()
    {
        using var session = Start();
        var next = session.Settings;
        next.Modules.Enabled["vendor"] = false;

        var result = session.ApplySettings(next);

        Assert.True(result.Succeeded);
        Assert.Contains(result.RestartRequired, r => r.StartsWith("modules.enabled.vendor", StringComparison.Ordinal));
        Assert.True(session.Modules.Single(m => m.Info.Id == "vendor").RestartPending);
    }

    [Fact]
    public void Returning_restart_settings_to_their_start_values_needs_no_restart()
    {
        using var session = Start();
        var next = session.Settings;
        next.History.Tier0Buckets = 60;
        session.ApplySettings(next);

        next.History.Tier0Buckets = 600;
        var result = session.ApplySettings(next);

        Assert.Empty(result.RestartRequired);
    }

    [Fact]
    public void Settings_returns_a_copy()
    {
        using var session = Start();

        session.Settings.Display.Accent = "#000000";

        Assert.Equal("#4FD1E0", session.Settings.Display.Accent);
    }

    [Fact]
    public void Hand_edited_settings_file_is_reloaded_and_applied()
    {
        using var session = Start(interactive: true);
        var changed = 0;
        session.SettingsChanged += () => Interlocked.Increment(ref changed);
        Wait.Until(() => session.GetStatistics().TickCount >= 2, "ticks");

        var edited = FastSettings();
        edited.Collection.FastIntervalMilliseconds = 3_600_000; // effectively stops interactive sampling
        edited.Modules.Enabled["vendor"] = false;
        edited.Display.Accent = "#ABCDEF";
        File.WriteAllText(SettingsPath, SettingsToml.Serialize(edited));

        Wait.Until(() => Volatile.Read(ref changed) >= 1, "SettingsChanged");
        Assert.Equal("#ABCDEF", session.Settings.Display.Accent);
        Assert.False(session.Modules.Single(m => m.Info.Id == "vendor").Enabled);
        Thread.Sleep(150);
        var ticks = session.GetStatistics().TickCount;
        Thread.Sleep(400);
        Assert.Equal(ticks, session.GetStatistics().TickCount);
    }

    [Fact]
    public void Invalid_hand_edit_keeps_the_running_settings_and_is_diagnosed()
    {
        using var session = Start();
        var changed = 0;
        session.SettingsChanged += () => Interlocked.Increment(ref changed);

        File.WriteAllText(SettingsPath, "[collection]\nfast_interval_milliseconds = 5\n");

        Wait.Until(() => session.Diagnostics.Any(d => d.Contains("fast_interval_milliseconds", StringComparison.Ordinal)),
            "diagnostic");
        Assert.Equal(0, Volatile.Read(ref changed));
        Assert.Equal(50, session.Settings.Collection.FastIntervalMilliseconds);
        Assert.Equal("[collection]\nfast_interval_milliseconds = 5\n", File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void Invalid_settings_file_at_start_runs_on_defaults_and_keeps_the_file()
    {
        File.WriteAllText(SettingsPath, "this is = = not toml");

        using var session = LocalSession.Start(new LocalSessionOptions
        {
            SettingsPath = SettingsPath,
            InMemory = true,
            Services = CreateServices,
        });

        Assert.Equal(1000, session.Settings.Collection.FastIntervalMilliseconds);
        Assert.Contains(session.Diagnostics, d => d.StartsWith("Settings file not used", StringComparison.Ordinal));
        Assert.Equal("this is = = not toml", File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void In_memory_without_a_settings_path_touches_no_file()
    {
        using var session = LocalSession.Start(new LocalSessionOptions { InMemory = true, Services = CreateServices });
        var next = session.Settings;
        next.Display.Accent = "#010203";

        var result = session.ApplySettings(next);

        Assert.True(result.Succeeded);
        Assert.Equal("#010203", session.Settings.Display.Accent);
        Assert.Equal(0UL, session.GetResourceUsage().HistoryFileBytes);
    }

    [Fact]
    public void RequestSensor_keeps_an_on_demand_sensor_sampled()
    {
        using var session = Start();

        using (session.RequestSensor(new SensorId("cpu/utilization")))
        {
            Wait.Until(() => session.GetStatistics().TickCount >= 2, "ticks");
        }

        Assert.Equal(42, session.Latest.Get(new SensorId("cpu/utilization")).Raw);
    }

    [Fact]
    public void Resource_usage_is_reported()
    {
        using var session = Start();
        Wait.Until(() => session.GetStatistics().TickCount >= 3, "ticks");

        var usage = session.GetResourceUsage();

        Assert.True(usage.PrivateBytes > 0);
        Assert.True(usage.WorkingSetBytes > 0);
        Assert.True(usage.AverageTick > TimeSpan.Zero);
        Assert.False(double.IsNegative(usage.CpuPercentOfOneCore));
    }

    [Fact]
    public void Dispose_stops_sampling_and_releases_everything_once()
    {
        var session = Start();
        Wait.Until(() => session.GetStatistics().TickCount >= 2, "ticks");

        session.Dispose();
        var ticks = session.GetStatistics().TickCount;
        Thread.Sleep(200);
        session.Dispose();

        Assert.Equal(ticks, session.GetStatistics().TickCount);
        Assert.Equal(1, _host.DisposeCount);
        Assert.Equal(1, Provider("base").DisposeCount);
        Assert.Equal(1, Provider("vendor").DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => session.ApplySettings(new HelmSettings()));
        Assert.Throws<ObjectDisposedException>(() => session.SetInteractive(true));
    }
}
