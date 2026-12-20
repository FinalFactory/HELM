using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

/// <summary>
/// <see cref="LocalSession"/> creates, feeds and disposes the per-process history: a fake process source on the real
/// engine thread, read back through <see cref="IHelmSession.ProcessHistory"/>.
/// </summary>
public sealed class ProcessHistoryWiringTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeProcessSource _processSource = new();

    public void Dispose() => _dir.Dispose();

    private PlatformServices CreateServices() => new FakeBackend(builder =>
    {
        builder.AddFeature<IProcessSource>(_processSource);
        builder.AddModule(new ModuleInfo("base", "Base", "Always there."),
            () => new FakeProvider("base", "cpu", "utilization"));
    }).Build();

    private static HelmSettings FastSettings()
    {
        var settings = new HelmSettings();
        settings.Collection.FastIntervalMilliseconds = 50;
        settings.Collection.SlowIntervalMilliseconds = 50;
        settings.Collection.ProcessIntervalMilliseconds = 50;
        settings.Collection.BackgroundProcessIntervalMilliseconds = 50;
        settings.History.MaxDiskMegabytes = 1;
        return settings;
    }

    private LocalSession Start(HelmSettings settings, bool inMemory = true)
    {
        var path = _dir.File("settings.toml");
        using (var store = new SettingsStore(path))
        {
            store.Save(settings);
        }

        return LocalSession.Start(new LocalSessionOptions
        {
            SettingsPath = path,
            HistoryPath = _dir.File("history.bin"),
            InMemory = inMemory,
            Services = CreateServices,
        });
    }

    [Fact]
    public void The_busiest_group_is_in_the_process_history()
    {
        using var session = Start(FastSettings());
        session.ProcessesVisible = true;

        // The fake source gives pid 102 three times the CPU time of pid 100 on every read.
        IReadOnlyList<ProcessHistoryEntry> top = [];
        Wait.Until(() => (top = session.ProcessHistory.GetTop(DateTimeOffset.UtcNow, 3)).Count == 3,
            "three groups in the process history");

        Assert.Equal(["proc102", "proc101", "proc100"], top.Select(static e => e.Name));
        Assert.All(top, static e => Assert.True(e.CpuPercent > 0));
        Assert.IsType<ProcessHistory>(session.ProcessHistory);
    }

    [Fact]
    public void In_the_background_the_threshold_applies()
    {
        var settings = FastSettings();
        settings.Collection.PerProcessHistoryThresholdPercent = 100;
        using var session = Start(settings);
        var updates = 0;
        session.ProcessesUpdated += () => Interlocked.Increment(ref updates);

        Wait.Until(() => Volatile.Read(ref updates) >= 4, "background process reads");

        Assert.False(session.ProcessesVisible);
        Assert.Empty(session.ProcessHistory.GetTop(DateTimeOffset.UtcNow, 3));
    }

    [Fact]
    public void Switching_per_process_history_off_stops_recording()
    {
        var settings = FastSettings();
        settings.Collection.PerProcessHistory = false;
        using var session = Start(settings);
        session.ProcessesVisible = true;
        var updates = 0;
        session.ProcessesUpdated += () => Interlocked.Increment(ref updates);

        Wait.Until(() => Volatile.Read(ref updates) >= 4, "process reads");

        Assert.Empty(session.ProcessHistory.GetTop(DateTimeOffset.UtcNow, 3));

        settings.Collection.PerProcessHistory = true;
        Assert.True(session.ApplySettings(settings).Succeeded);
        Wait.Until(() => session.ProcessHistory.GetTop(DateTimeOffset.UtcNow, 3).Count > 0, "recording after Apply");
    }

    [Fact]
    public void History_off_means_no_process_history()
    {
        var settings = FastSettings();
        settings.History.Enabled = false;
        using var session = Start(settings);

        Assert.Same(EmptyProcessHistory.Instance, session.ProcessHistory);
    }

    [Fact]
    public void The_process_history_file_sits_next_to_the_history_and_is_kept()
    {
        var moment = DateTimeOffset.UtcNow;
        using (var session = Start(FastSettings(), inMemory: false))
        {
            session.ProcessesVisible = true;
            Wait.Until(() => session.ProcessHistory.GetTop(moment = DateTimeOffset.UtcNow, 3).Count == 3,
                "process history");
        }

        var file = _dir.File(ProcessHistoryOptions.DefaultFileName);
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(ProcessHistoryOptions.NamesPath(file)));

        // After a restart the recorded groups are still there, with their names.
        using var restarted = Start(FastSettings(), inMemory: false);
        Assert.Contains(restarted.ProcessHistory.GetTop(moment, 3), static e => e.Name == "proc102");
    }
}
