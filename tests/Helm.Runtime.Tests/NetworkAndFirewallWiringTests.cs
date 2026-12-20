using System.Diagnostics.CodeAnalysis;
using System.Net;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

/// <summary>
/// <see cref="LocalSession"/> with the network and firewall features: delegation, failures as diagnostics, the
/// network activity scans, and the expensive process fields switched by the visible columns.
/// </summary>
public sealed class NetworkAndFirewallWiringTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeConnections _connections = new();
    private readonly FakeFirewall _firewall = new();
    private readonly OptionsProcessSource _processes = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Without_the_features_everything_is_not_supported()
    {
        using var session = Start(FastSettings(), builder => { });

        Assert.Null(session.GetConnections());
        Assert.Same(EmptyNetworkActivity.Instance, session.NetworkActivity);
        Assert.Null(session.GetFirewall());
        Assert.Null(session.GetFirewallRules());
        Assert.Null(session.GetBlockedConnections(DateTimeOffset.MinValue));
        Assert.False(session.TryBlockProgram("C:\\x.exe", FirewallDirection.Outbound, out var failure));
        Assert.NotNull(failure);
        Assert.False(session.TryRemoveFirewallRule("id", out failure));
        Assert.NotNull(failure);
    }

    [Fact]
    public void Firewall_calls_are_passed_through_and_failures_become_diagnostics()
    {
        using var session = Start(FastSettings(), builder => builder.AddFeature<IFirewall>(_firewall));

        Assert.Equal("Test firewall", session.GetFirewall()!.Name);
        Assert.Single(session.GetFirewallRules()!);
        Assert.Single(session.GetBlockedConnections(DateTimeOffset.MinValue)!);
        Assert.True(session.TryBlockProgram("C:\\game.exe", FirewallDirection.Outbound, out var failure));
        Assert.Null(failure);
        Assert.Equal(("C:\\game.exe", FirewallDirection.Outbound), _firewall.Blocked);
        Assert.True(session.TryRemoveFirewallRule("helm-1", out _));

        _firewall.Throw = true;
        Assert.Null(session.GetFirewallRules());
        Assert.Contains(session.Diagnostics, static d => d.StartsWith("Firewall rules could not be read", StringComparison.Ordinal));
        Assert.False(session.TryBlockProgram("C:\\game.exe", FirewallDirection.Inbound, out failure));
        Assert.Contains("denied", failure, StringComparison.Ordinal);

        _firewall.Throw = false;
        Assert.NotNull(session.GetFirewallRules());
        Assert.DoesNotContain(session.Diagnostics, static d => d.StartsWith("Firewall rules", StringComparison.Ordinal));

        // A firewall that cannot list blocked connections answers "not available", not an empty list.
        _firewall.CanListBlocked = false;
        Assert.Null(session.GetBlockedConnections(DateTimeOffset.MinValue));
    }

    [Fact]
    public void Connections_come_from_the_platform_and_a_failure_is_a_diagnostic()
    {
        _connections.Set(Connection(100, "93.184.216.34", 443));
        using var session = Start(FastSettings(), Features);

        Assert.Single(session.GetConnections()!);
        _connections.Throw = true;
        Assert.Null(session.GetConnections());
        Assert.Contains(session.Diagnostics, static d => d.StartsWith("Connections could not be listed", StringComparison.Ordinal));
    }

    [Fact]
    public void Network_activity_scans_in_the_background_and_logs_by_application()
    {
        _connections.Set(Connection(100, "93.184.216.34", 443), Connection(0, "10.0.0.1", 80));
        using var session = Start(FastSettings(), Features);
        session.ProcessesVisible = true;

        // The process list must name pid 100 before its connection can be attributed to it.
        Wait.Until(() => session.Processes.Processes.Count > 0, "a process list");
        IReadOnlyList<ConnectionLogEntry> log = [];
        Wait.Until(() => (log = session.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue))
            .Any(static e => e.Name == "proc100"), "the connection logged under its application");

        Assert.IsType<NetworkActivityRecorder>(session.NetworkActivity);
        Assert.Contains(log, static e => e.AppKey == NetworkActivityRecorder.SystemAppKey && e.RemoteAddress == "10.0.0.1");
        Assert.All(log, static e => Assert.True(e.IsOpen));
    }

    [Fact]
    public void Network_activity_scans_without_a_process_list_too()
    {
        _connections.Set(Connection(100, "93.184.216.34", 443));
        using var session = Start(FastSettings(), builder => builder.AddFeature<INetworkConnectionSource>(_connections));

        Wait.Until(() => session.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue)
            .Any(static e => e.AppKey == NetworkActivityRecorder.SystemAppKey), "the connection logged under system");
    }

    [Fact]
    public void Network_activity_switched_off_does_not_scan()
    {
        var settings = FastSettings();
        settings.Collection.NetworkActivity = false;
        using var session = Start(settings, Features);
        Wait.Until(() => session.Processes.Processes.Count > 0, "a process list");
        Thread.Sleep(300);

        Assert.Equal(0, _connections.Calls);
        Assert.Empty(session.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue));
    }

    [Fact]
    public void Network_activity_is_kept_next_to_the_history()
    {
        _connections.Set(Connection(0, "10.0.0.1", 80));
        using (var session = Start(FastSettings(), Features, inMemory: false))
        {
            Wait.Until(() => session.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue).Count > 0, "a logged connection");
        }

        Assert.True(File.Exists(_dir.File(HelmPaths.NetworkActivityFileName)));
        Assert.True(File.Exists(NetworkActivityOptions.LogPath(_dir.File(HelmPaths.NetworkActivityFileName))));
    }

    [Fact]
    public void Expensive_fields_follow_the_visible_columns_only_while_shown()
    {
        var settings = FastSettings();
        settings.Display.ProcessColumns = ["name", "gdi-objects"];
        using var session = Start(settings, Features);
        Wait.Until(() => session.IsReady, "the platform");
        Assert.Equal(ProcessFields.None, _processes.EnabledExpensiveFields);

        session.ProcessesVisible = true;
        Assert.Equal(ProcessFields.GuiObjects, _processes.EnabledExpensiveFields);

        var changed = session.Settings;
        changed.Display.ProcessColumns = ["name", "cpu"];
        Assert.True(session.ApplySettings(changed).Succeeded);
        Assert.Equal(ProcessFields.None, _processes.EnabledExpensiveFields);

        changed.Display.ProcessColumns = ["user-objects"];
        session.ApplySettings(changed);
        Assert.Equal(ProcessFields.GuiObjects, _processes.EnabledExpensiveFields);

        session.SetInteractive(false);
        Assert.Equal(ProcessFields.None, _processes.EnabledExpensiveFields);
    }

    [Fact]
    public void Column_keys_map_to_expensive_fields()
    {
        Assert.Equal(ProcessFields.GuiObjects, ProcessColumnFields.ExpensiveFieldsFor(["name", "GDI-Objects"]));
        Assert.Equal(ProcessFields.None, ProcessColumnFields.ExpensiveFieldsFor(["name", "cpu", "memory"]));
        Assert.Equal(ProcessFields.None, ProcessColumnFields.ExpensiveFieldsFor(null));
    }

    [Fact]
    public void Column_keys_map_to_metric_fields()
    {
        foreach (var key in new[] { "gpu", "GPU-Engine", "gpu-dedicated", "gpu-shared" })
        {
            Assert.Equal(ProcessFields.Gpu, ProcessColumnFields.MetricFieldsFor(["name", key]));
        }

        Assert.Equal(ProcessFields.None, ProcessColumnFields.MetricFieldsFor(["name", "cpu", "network"]));
        Assert.Equal(ProcessFields.None, ProcessColumnFields.MetricFieldsFor(null));
    }

    [Fact]
    public void Per_process_gpu_is_read_only_while_a_gpu_column_is_shown()
    {
        var gpu = new CountingMetricSource(ProcessFields.Gpu);
        var settings = FastSettings();
        settings.Display.ProcessColumns = ["name", "gpu"];
        using var session = Start(settings, builder =>
        {
            Features(builder);
            builder.AddMultiFeature<IProcessMetricSource>(gpu);
        });

        // Processes are read in the background (per-process history), but nobody shows the GPU column.
        var reads = _processes.Reads;
        Wait.Until(() => _processes.Reads > reads + 3, "background process reads");
        Assert.Equal(0, gpu.Reads);
        Assert.Equal(ProcessFields.None, session.Processes.Fields & ProcessFields.Gpu);

        session.ProcessesVisible = true;
        Wait.Until(() => (session.Processes.Fields & ProcessFields.Gpu) != 0 && gpu.Reads > 0, "GPU read while shown");

        var changed = session.Settings;
        changed.Display.ProcessColumns = ["name", "cpu"];
        Assert.True(session.ApplySettings(changed).Succeeded);
        Wait.Until(() => (session.Processes.Fields & ProcessFields.Gpu) == 0, "GPU column hidden");
        var gpuReads = gpu.Reads;
        reads = _processes.Reads;
        Wait.Until(() => _processes.Reads > reads + 3, "more process reads");
        Assert.Equal(gpuReads, gpu.Reads);
    }

    [Fact]
    public void Connections_are_not_listed_again_while_the_activity_scan_is_recent()
    {
        // The Activity page and the recorder each listed every socket every 2 s.
        var settings = FastSettings();
        settings.Collection.NetworkActivityIntervalMilliseconds = 60_000;
        _connections.Set(Connection(0, "10.0.0.1", 80));
        using var session = Start(settings, Features);
        Wait.Until(() => session.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue).Count > 0, "the first scan");

        var calls = _connections.Calls;
        Assert.Single(session.GetConnections()!);
        Assert.Equal(calls, _connections.Calls);
    }

    [Fact]
    public void Connections_are_listed_when_network_activity_is_off()
    {
        var settings = FastSettings();
        settings.Collection.NetworkActivity = false;
        _connections.Set(Connection(0, "10.0.0.1", 80));
        using var session = Start(settings, Features);

        Assert.Single(session.GetConnections()!);
        Assert.Equal(1, _connections.Calls);
    }

    [Fact]
    public void Processes_are_read_in_the_background_for_attributing_connections()
    {
        // Without per-process history and with nobody showing processes, the tracker stopped, and the recorder put
        // connections under whatever process had their pid when it stopped.
        var settings = FastSettings();
        settings.Collection.PerProcessHistory = false;
        _connections.Set(Connection(100, "93.184.216.34", 443));
        using var session = Start(settings, Features);
        session.SetInteractive(false);

        Wait.Until(() => _processes.Reads > 3, "background process reads");
        Wait.Until(() => session.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue)
            .Any(static e => e.Name == "proc100"), "the connection logged under its application");

        // Network activity off: nothing needs the process list in the background.
        var changed = session.Settings;
        changed.Collection.NetworkActivity = false;
        Assert.True(session.ApplySettings(changed).Succeeded);
        Thread.Sleep(200);
        var reads = _processes.Reads;
        Thread.Sleep(300);
        Assert.Equal(reads, _processes.Reads);
    }

    [Fact]
    public void Background_network_scans_default_to_every_30_seconds()
    {
        Assert.Equal(30_000, new HelmSettings().Collection.NetworkActivityIntervalMilliseconds);
    }

    private void Features(PlatformBuilder builder)
    {
        builder.AddFeature<IProcessSource>(_processes);
        builder.AddFeature<INetworkConnectionSource>(_connections);
    }

    private static HelmSettings FastSettings()
    {
        var settings = new HelmSettings();
        settings.Collection.FastIntervalMilliseconds = 50;
        settings.Collection.SlowIntervalMilliseconds = 50;
        settings.Collection.ProcessIntervalMilliseconds = 50;
        settings.Collection.BackgroundProcessIntervalMilliseconds = 50;
        settings.Collection.NetworkActivityIntervalMilliseconds = 50;
        settings.History.MaxDiskMegabytes = 1;
        settings.History.ProcessHistoryMegabytes = 1;
        return settings;
    }

    private LocalSession Start(HelmSettings settings, Action<PlatformBuilder> configure, bool inMemory = true)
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
            Services = () => new FakeBackend(builder =>
            {
                builder.AddModule(new ModuleInfo("base", "Base", "Always there."),
                    () => new FakeProvider("base", "cpu", "utilization"));
                configure(builder);
            }).Build(),
        });
    }

    private static NetworkConnection Connection(int pid, string address, int port) =>
        new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Loopback, 50_000),
            new IPEndPoint(IPAddress.Parse(address), port), ConnectionState.Established, pid);

    private sealed class FakeConnections : INetworkConnectionSource
    {
        private volatile NetworkConnection[] _connections = [];
        private int _calls;

        public volatile bool Throw;

        public int Calls => Volatile.Read(ref _calls);

        public void Set(params NetworkConnection[] connections) => _connections = connections;

        public IReadOnlyList<NetworkConnection> GetConnections()
        {
            Interlocked.Increment(ref _calls);
            return Throw ? throw new InvalidOperationException("denied") : _connections;
        }
    }

    private sealed class FakeFirewall : IFirewall
    {
        public volatile bool Throw;

        public bool CanListBlocked { get; set; } = true;

        public (string Program, FirewallDirection Direction)? Blocked { get; private set; }

        public FirewallInfo GetInfo() => new("Test firewall", true, true, CanListBlocked, []);

        public IReadOnlyList<FirewallRule> GetRules() => Throw ? throw new UnauthorizedAccessException("denied")
            : [new FirewallRule("helm-1", "HELM block", true, FirewallDirection.Outbound, FirewallAction.Block,
                "C:\\game.exe", "Any", null, null, true)];

        public IReadOnlyList<BlockedConnection> GetBlockedConnections(DateTimeOffset since) =>
            [new BlockedConnection(DateTimeOffset.UnixEpoch, FirewallDirection.Inbound, TransportProtocol.Tcp, null, null, 0, null)];

        public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
        {
            if (Throw)
            {
                throw new UnauthorizedAccessException("denied");
            }

            Blocked = (program, direction);
            failure = null;
            return true;
        }

        public bool TryRemoveRule(string id, out string? failure)
        {
            failure = null;
            return id == "helm-1";
        }
    }

    /// <summary>A metric source that counts its reads and lists nothing.</summary>
    private sealed class CountingMetricSource(ProcessFields fields) : IProcessMetricSource
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public ProcessFields Fields => fields;

        public bool Read(Dictionary<int, ProcessMetrics> metrics)
        {
            Interlocked.Increment(ref _reads);
            metrics.Clear();
            return true;
        }
    }

    /// <summary>The runtime's fake process source plus the expensive-field switch.</summary>
    private sealed class OptionsProcessSource : IProcessSource, IProcessSourceOptions
    {
        private readonly FakeProcessSource _inner = new();
        private int _enabled;

        public int Reads => _inner.Reads;

        public ProcessFields SupportedFields => _inner.SupportedFields | ProcessFields.GuiObjects;

        public ProcessFields ExpensiveFields => ProcessFields.GuiObjects;

        public ProcessFields EnabledExpensiveFields
        {
            get => (ProcessFields)Volatile.Read(ref _enabled);
            set => Volatile.Write(ref _enabled, (int)value);
        }

        public bool Read(List<ProcessCounters> processes) => _inner.Read(processes);

        public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details) =>
            _inner.TryGetDetails(processId, startTimeTicks, out details);
    }
}
