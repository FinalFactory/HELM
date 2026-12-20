using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Ipc.Client;
using Helm.Ipc.Server;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Tests;

/// <summary>A collector server and a <see cref="RemoteSession"/> over a real socket in a temp directory.</summary>
public sealed class ServerClientTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly TestSession _session;
    private readonly List<IDisposable> _owned = [];

    public ServerClientTests()
    {
        _session = new TestSession(_clock);
        _session.Provider.Set(TestProvider.Total, 12.5);
        _session.Provider.Set(TestProvider.Core(2), 50);
        _session.Provider.Set(TestProvider.GpuPower, 320);
    }

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _session.Dispose();
        _dir.Dispose();
    }

    private string SocketPath => _dir.File("c.sock");

    private CollectorServer StartServer(TestSession? session = null, bool acceptChanges = true, long maxQueued = 32L << 20)
    {
        var server = new CollectorServer(session ?? _session, new CollectorServerOptions
        {
            SocketPath = SocketPath,
            Role = "child",
            AcceptChanges = acceptChanges,
            MaxQueuedBytesPerClient = maxQueued,
        });
        server.Start();
        _owned.Add(server);
        return server;
    }

    private RemoteSession Connect(bool reconnect = false)
    {
        var client = RemoteSession.Connect(new RemoteSessionOptions
        {
            SocketPath = SocketPath,
            Reconnect = reconnect,
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            TimeProvider = _clock,
            CallTimeout = TimeSpan.FromSeconds(5),
        });
        _owned.Add(client);
        return client;
    }

    [Fact]
    public void No_collector_means_no_session()
    {
        Assert.Null(RemoteSession.TryConnect(new RemoteSessionOptions { SocketPath = SocketPath }, out var error));
        Assert.NotNull(error);
        Assert.Null(CollectorProbe.TryGetWelcome(SocketPath, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Catalog_values_and_collector_facts_arrive()
    {
        _session.Run(2, TimeSpan.FromSeconds(1));
        StartServer();
        using var client = Connect();

        Assert.Equal(CollectorKind.Remote, client.Collector.Kind);
        Assert.Equal($"child (pid {Environment.ProcessId})", client.Collector.Description);
        Assert.Equal("testos", client.PlatformName);
        Assert.Equal(("test-host", "TestOS 1", "1.2.3"), (client.Host!.HostName, client.Host.OsName, client.Host.OsVersion));
        Assert.Equal(_session.Host!.BootTime, client.Host.BootTime);
        Assert.Equal(TestSession.Tiers, client.History.Tiers);
        Assert.NotNull(client.ProcessControl);

        Wait.Until(() => client.Latest.Sequence > 0, "the first frame");
        var local = _session.Latest;
        var remote = client.Latest;
        Assert.Equal(local.Time, remote.Time);
        Assert.Equal(12.5, remote.Get(SensorRole.CpuTotalUtilization).Raw);
        Assert.Equal(50, remote.Get(TestProvider.Core(2)).Raw);
        Assert.Equal(8L << 30, remote.Get(MemoryProvider.Used).Raw);
        Assert.False(remote.Get(TestProvider.OnDemand).IsAvailable);

        // The mirrored catalog has the same sensors, components and providers, in the same order.
        Assert.Equal(local.Catalog.Sensors.Select(s => (s.Id, s.Index, s.Name, s.Kind, s.Role, s.Cost, s.Component, s.Provider)),
            remote.Catalog.Sensors.Select(s => (s.Id, s.Index, s.Name, s.Kind, s.Role, s.Cost, s.Component, s.Provider)));
        Assert.Equal(local.Catalog.Components.Select(c => (c.Id, c.Kind, c.Name, c.Parent)),
            remote.Catalog.Components.Select(c => (c.Id, c.Kind, c.Name, c.Parent)));
        Assert.True(remote.Catalog.TryGetComponent(ComponentIds.CpuPackage(0), out var package));
        Assert.Equal("Test", package.GetProperty(ComponentProperties.Vendor));
        Assert.Equal("", package.GetProperty("empty"));
        Assert.Equal(4, remote.Catalog.FindAll(SensorRole.CpuCoreUtilization).Count);

        // Values follow every tick.
        var arrived = 0;
        client.SampleArrived += () => Interlocked.Increment(ref arrived);
        _session.Provider.Set(TestProvider.Core(2), 75);
        _session.Run(1, TimeSpan.FromSeconds(1));
        Wait.Until(() => client.Latest.Get(TestProvider.Core(2)).Raw == 75, "the new value");
        Wait.Until(() => Volatile.Read(ref arrived) > 0, "SampleArrived");
        Assert.Equal(_session.Latest.Time, client.Latest.Time);
    }

    [Fact]
    public void Catalog_changes_reach_the_client()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        using var client = Connect();
        Wait.Until(() => client.Latest.Sequence > 0, "the first frame");
        var before = client.Latest.Catalog;
        Assert.False(before.TryGetSensor(TestProvider.Extra, out _));

        _session.Provider.SetExtraDevice(true);
        _session.Provider.Set(TestProvider.Extra, 1e6);
        _session.Run(1, TimeSpan.FromSeconds(1));
        Wait.Until(() => client.Latest.Get(TestProvider.Extra).Raw == 1e6, "the new disk's value");
        Assert.True(client.Latest.Catalog.Version > before.Version);
        Assert.Equal(_session.Latest.Catalog.Sensors.Select(s => s.Id), client.Latest.Catalog.Sensors.Select(s => s.Id));
        Assert.Equal(12.5, client.Latest.Get(TestProvider.Total).Raw);

        _session.Provider.SetExtraDevice(false);
        _session.Run(1, TimeSpan.FromSeconds(1));
        Wait.Until(() => !client.Latest.Catalog.TryGetSensor(TestProvider.Extra, out _), "the disk to disappear");
    }

    [Fact]
    public void History_reads_match_the_collector_store_exactly()
    {
        // 75 minutes of data at 1 s: every tier holds data and the coarse tiers carry older buckets.
        _session.Run(75 * 60, TimeSpan.FromSeconds(1), i => (i * 7) % 101);
        StartServer();
        using var client = Connect();
        Wait.Until(() => client.Latest.Sequence > 0, "the first frame");

        Assert.True(client.History.Contains(TestProvider.Total));
        Assert.False(client.History.Contains(new SensorId("nothing/here")));
        AssertSameHistory(client, TestProvider.Total, seed: 1);
        Assert.Equal(_session.Store.GetRange(TestProvider.Total), client.History.GetRange(TestProvider.Total));

        // New frames: the client fetches the tails before raising SampleArrived.
        var arrived = new ManualResetEventSlim();
        client.SampleArrived += arrived.Set;
        for (var round = 0; round < 5; round++)
        {
            arrived.Reset();
            _session.Run(round == 2 ? 95 : 3, TimeSpan.FromSeconds(1), i => 100 - i);
            Assert.True(arrived.Wait(TimeSpan.FromSeconds(10)), "SampleArrived after new frames");
            Wait.Until(() => client.Latest.Time == _session.Latest.Time, "the latest frame");
            AssertSameHistory(client, TestProvider.Total, seed: 10 + round);
        }
    }

    private void AssertSameHistory(RemoteSession client, SensorId sensor, int seed)
    {
        var now = _clock.GetUtcNow();
        var random = new Random(seed);
        var expected = new HistoryPoint[600];
        var actual = new HistoryPoint[600];
        var cases = new List<(TimeSpan From, TimeSpan To, TimeSpan Resolution)>
        {
            (TimeSpan.FromHours(2), TimeSpan.Zero, TimeSpan.FromSeconds(1)),
            (TimeSpan.FromHours(2), TimeSpan.Zero, TimeSpan.FromSeconds(10)),
            (TimeSpan.FromHours(2), TimeSpan.Zero, TimeSpan.FromMinutes(1)),
            (TimeSpan.FromMinutes(1), TimeSpan.Zero, TimeSpan.FromSeconds(1)),
            (TimeSpan.FromSeconds(30.5), TimeSpan.FromSeconds(29.5), TimeSpan.FromSeconds(1)),
        };
        for (var i = 0; i < 300; i++)
        {
            // Like a graph's pixel columns: arbitrary spans, sub-second edges, every resolution class.
            var from = TimeSpan.FromSeconds(random.NextDouble() * 5000);
            var to = from * random.NextDouble();
            cases.Add((from, to, TimeSpan.FromSeconds(Math.Max(0.1, (from - to).TotalSeconds * random.NextDouble() * 2))));
        }

        foreach (var (from, to, resolution) in cases)
        {
            var e = _session.Store.Read(sensor, now - from, now - to, resolution, expected);
            var a = client.History.Read(sensor, now - from, now - to, resolution, actual);
            Assert.True(e == a, $"count {a} != {e} for [{from}, {to}] at {resolution}");
            for (var p = 0; p < e; p++)
            {
                Assert.True(Same(expected[p], actual[p]), $"point {p} of [{from}, {to}] at {resolution}: {actual[p]} != {expected[p]}");
            }
        }

        // A small destination gets the oldest points, like the store.
        var small = new HistoryPoint[3];
        Assert.Equal(_session.Store.Read(sensor, now.AddMinutes(-5), now, TimeSpan.FromSeconds(1), small.AsSpan()),
            client.History.Read(sensor, now.AddMinutes(-5), now, TimeSpan.FromSeconds(1), actual.AsSpan(0, 3)));
        Assert.Equal(small, actual[..3]);
    }

    private static bool Same(HistoryPoint a, HistoryPoint b) =>
        a.Time == b.Time && a.Min.Equals(b.Min) && a.Average.Equals(b.Average) && a.Max.Equals(b.Max);

    [Fact]
    public void Collector_without_history_reports_none()
    {
        using var session = new TestSession(_clock, withHistory: false);
        session.Run(1, TimeSpan.FromSeconds(1));
        StartServer(session);
        using var client = Connect();
        Assert.Empty(client.History.Tiers);
        Assert.False(client.History.Contains(TestProvider.Total));
        Assert.Equal(0, client.History.Read(TestProvider.Total, _clock.GetUtcNow().AddHours(-1), _clock.GetUtcNow(),
            TimeSpan.FromSeconds(1), new HistoryPoint[10]));
        Assert.Null(client.History.GetRange(TestProvider.Total));
    }

    [Fact]
    public void Settings_apply_round_trips_and_raises_the_event()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        using var client = Connect();
        Assert.Equal(1000, client.Settings.Collection.FastIntervalMilliseconds);

        var changed = new ManualResetEventSlim();
        client.SettingsChanged += changed.Set;
        var settings = client.Settings;
        settings.Collection.FastIntervalMilliseconds = 500;
        settings.Display.MetricColors["cpu"] = "#112233";
        settings.Alerts.Rules.Add(new AlertRule { Id = "hot", Name = "Hot", Sensor = "role:GpuTemperature", Threshold = 85 });
        var result = client.ApplySettings(settings);

        Assert.True(result.Succeeded);
        Assert.Equal(["history.directory"], result.RestartRequired);
        Assert.Equal(500, _session.Settings.Collection.FastIntervalMilliseconds);
        Assert.Equal("#112233", _session.Settings.Display.MetricColors["cpu"]);
        Assert.Equal("role:GpuTemperature", Assert.Single(_session.Settings.Alerts.Rules).Sensor);
        Assert.Equal(500, client.Settings.Collection.FastIntervalMilliseconds);
        Assert.True(changed.Wait(TimeSpan.FromSeconds(10)), "SettingsChanged");

        var invalid = client.Settings;
        invalid.Collection.FastIntervalMilliseconds = 1;
        Assert.False(client.ApplySettings(invalid).Succeeded);
        Assert.Equal(500, _session.Settings.Collection.FastIntervalMilliseconds);
    }

    [Fact]
    public void Modules_apply_and_their_new_state_is_pushed()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        using var client = Connect();
        Assert.Equal(["cpu", "nvml"], client.Modules.Select(m => m.Info.Id));
        Assert.Equal("~0.1 ms", client.Modules[0].Info.Cost);
        Assert.True(client.Modules[1].Info.RequiresRestartToUnload);

        var result = client.ApplyModules(new Dictionary<string, bool> { ["nvml"] = true });
        Assert.Equal(["applied"], result.Messages);
        Assert.True(_session.LastModuleApply!["nvml"]);
        Wait.Until(() => client.Modules[1].Enabled, "the pushed module state");
    }

    [Fact]
    public void A_system_collector_refuses_changes()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer(acceptChanges: false);
        using var client = Connect();
        var settings = client.Settings;
        settings.Collection.FastIntervalMilliseconds = 500;
        var result = client.ApplySettings(settings);
        Assert.False(result.Succeeded);
        Assert.Contains("system service", result.Errors[0], StringComparison.Ordinal);
        Assert.Equal(1000, _session.Settings.Collection.FastIntervalMilliseconds);
        Assert.Contains("system service", client.ApplyModules(new Dictionary<string, bool> { ["cpu"] = false }).Messages[0],
            StringComparison.Ordinal);
        Assert.Null(_session.LastModuleApply);
        Assert.False(client.ProcessControl!.TryTerminate(1, 2, out var failure));
        Assert.Contains("system service", failure, StringComparison.Ordinal);
        Assert.Empty(_session.Control.Calls);
    }

    [Fact]
    public void Alerts_arrive_as_events_with_the_list()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        var existing = new AlertEvent("old", "Old", TestProvider.Total, 91, _clock.GetUtcNow().AddMinutes(-5), _clock.GetUtcNow());
        _session.RaiseAlert(existing);
        StartServer();
        using var client = Connect();
        Assert.Equal([existing], client.Alerts);

        var received = new List<AlertEvent>();
        client.AlertChanged += alert =>
        {
            lock (received)
            {
                received.Add(alert);
            }
        };
        var fired = new AlertEvent("hot", "GPU hot", TestProvider.GpuPower, 450, _clock.GetUtcNow(), null);
        _session.RaiseAlert(fired);
        Wait.Until(() =>
        {
            lock (received)
            {
                return received.Count == 1;
            }
        }, "AlertChanged");
        Assert.Equal(fired, received[0]);
        Assert.Equal([fired, existing], client.Alerts);
    }

    [Fact]
    public void Processes_history_and_control_go_through_the_collector()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        using var client = Connect();
        Assert.Same(ProcessSnapshot.Empty, client.Processes);

        var updated = 0;
        client.ProcessesUpdated += () => Interlocked.Increment(ref updated);
        var snapshot = new ProcessSnapshot(_clock.GetUtcNow(), ProcessFields.CpuTime | ProcessFields.ThreadCount,
            [new ProcessInfo(42, 1, 99, "app", "/usr/bin/app", "me", "/usr/bin/app", 3.5, 1 << 20, 1 << 19, 7, 12, double.NaN, double.NaN)]);
        _session.SetProcesses(snapshot);
        Wait.Until(() => client.Processes.Processes.Count == 1, "the process list");
        Assert.Equal(snapshot.Processes, client.Processes.Processes);
        Assert.Equal(7, client.Processes.ThreadCount);
        Wait.Until(() => Volatile.Read(ref updated) > 0, "ProcessesUpdated");

        client.ProcessesVisible = true;
        Wait.Until(() => _session.ProcessesVisible, "processes visible at the collector");
        client.ProcessesVisible = false;
        Wait.Until(() => !_session.ProcessesVisible, "processes hidden at the collector");

        Assert.True(client.ProcessControl!.TryTerminate(42, 99, out var failure));
        Assert.Null(failure);
        Assert.False(client.ProcessControl.TryTerminate(4, 1, out failure));
        Assert.Equal("Access denied.", failure);
        Assert.True(client.ProcessControl.TrySetPriority(42, 99, ProcessPriority.Idle, out _));
        Assert.Equal(["terminate 42 99", "terminate 4 1", "priority 42 99 Idle"], _session.Control.Calls);

        var top = client.ProcessHistory.GetTop(_clock.GetUtcNow(), 5);
        Assert.Equal(_session.ProcessHistory.GetTop(_clock.GetUtcNow(), 5), top);
        var points = new HistoryPoint[10];
        var count = client.ProcessHistory.Read("chrome", ProcessMetric.Memory, _clock.GetUtcNow().AddHours(-1),
            _clock.GetUtcNow(), TimeSpan.FromMinutes(1), points);
        Assert.Equal(3, count);
        Assert.Equal(1e9, points[2].Max);
    }

    [Fact]
    public void Unknown_per_process_gpu_and_network_stay_unknown_at_the_client()
    {
        // Unavailable is NaN end to end: the tracker's unknown values must not turn into 0 on the way to a window.
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        using var client = Connect();
        const ProcessFields fields = ProcessFields.CpuTime | ProcessFields.Gpu | ProcessFields.Network;
        var memoryOnly = new ProcessExtendedInfo
        {
            GpuPercent = double.NaN, GpuDedicatedBytes = 4096, NetworkReceiveRate = 10, NetworkSendRate = 0,
        };
        var unseen = new ProcessExtendedInfo { GpuPercent = double.NaN, NetworkReceiveRate = double.NaN, NetworkSendRate = double.NaN };
        _session.SetProcesses(new ProcessSnapshot(_clock.GetUtcNow(), fields,
        [
            new ProcessInfo(1, 0, 1, "game", null, null, "game", 1, 0, 0, 1, 1, double.NaN, double.NaN,
                Extended: memoryOnly),
            new ProcessInfo(2, 0, 1, "other", null, null, "other", 1, 0, 0, 1, 1, double.NaN, double.NaN,
                Unavailable: ProcessFields.Gpu | ProcessFields.Network, Extended: unseen),
        ]));
        Wait.Until(() => client.Processes.Processes.Count == 2, "the process list");

        var snapshot = client.Processes;
        var game = snapshot.Processes.Single(static p => p.ProcessId == 1);
        Assert.True(snapshot.Has(game, ProcessFields.Gpu));
        Assert.True(double.IsNaN(game.Extended!.GpuPercent));
        Assert.Equal(4096UL, game.Extended.GpuDedicatedBytes);
        Assert.Equal(10, game.Extended.NetworkReceiveRate);

        var other = snapshot.Processes.Single(static p => p.ProcessId == 2);
        Assert.False(snapshot.Has(other, ProcessFields.Gpu));
        Assert.False(snapshot.Has(other, ProcessFields.Network));
        Assert.True(double.IsNaN(other.Extended!.GpuPercent));
        Assert.True(double.IsNaN(other.Extended.NetworkReceiveRate));
        Assert.True(double.IsNaN(other.Extended.NetworkSendRate));
    }

    [Fact]
    public void Requests_interactive_state_and_statuses_are_forwarded_and_released_on_disconnect()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        Assert.False(_session.Interactive);
        var client = Connect();
        Wait.Until(() => _session.Interactive, "interactive while a UI is connected");

        var token = client.RequestSensor(TestProvider.OnDemand);
        Wait.Until(() => _session.RequestCount(TestProvider.OnDemand) == 1, "the request at the collector");
        _session.Provider.Set(TestProvider.OnDemand, 1200);
        _session.Run(1, TimeSpan.FromSeconds(1));
        Wait.Until(() => client.Latest.Get(TestProvider.OnDemand).Raw == 1200, "the on-demand value");

        client.SetInteractive(false);
        Wait.Until(() => !_session.Interactive, "background when the window is hidden");
        client.SetInteractive(true);
        Wait.Until(() => _session.Interactive, "fast again");
        client.SampleNow();
        Wait.Until(() => _session.SampleNowCalls == 1, "SampleNow");

        Assert.Equal(_session.GetProviderStatuses().Select(s => s.Name), client.GetProviderStatuses().Select(s => s.Name));
        Assert.Equal(_session.GetStatistics().TickCount, client.GetStatistics().TickCount);
        Assert.Equal(client.Latest.Catalog.Version, client.GetStatistics().CatalogVersion);
        Assert.Contains("test: no temperatures", client.Diagnostics);
        Assert.Equal(_session.GetResourceUsage(), client.GetResourceUsage());

        token.Dispose();
        Wait.Until(() => _session.RequestCount(TestProvider.OnDemand) == 0, "the release");
        client.RequestSensor(TestProvider.OnDemand);
        Wait.Until(() => _session.RequestCount(TestProvider.OnDemand) == 1, "a second request");

        client.Dispose();
        Wait.Until(() => _session.RequestCount(TestProvider.OnDemand) == 0, "requests released on disconnect");
        Wait.Until(() => !_session.Interactive, "background without clients");
    }

    [Fact]
    public void A_restarted_collector_is_reconnected_and_values_are_unavailable_meanwhile()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        var server = StartServer();
        using var client = Connect(reconnect: true);
        Wait.Until(() => client.Latest.Get(TestProvider.Total).Raw == 12.5, "the first value");
        using var request = client.RequestSensor(TestProvider.OnDemand);
        Wait.Until(() => _session.RequestCount(TestProvider.OnDemand) == 1, "the request");
        var connection = new List<bool>();
        client.ConnectionChanged += connected =>
        {
            lock (connection)
            {
                connection.Add(connected);
            }
        };

        server.Dispose();
        Wait.Until(() => !client.IsConnected, "the disconnect");
        Wait.Until(() => !client.Latest.Get(TestProvider.Total).IsAvailable, "values to become unavailable");
        Assert.Equal("disconnected", client.Collector.Description);
        Assert.Contains(client.Diagnostics, d => d.StartsWith("Collector disconnected", StringComparison.Ordinal));
        Assert.Equal(0, _session.RequestCount(TestProvider.OnDemand));
        // Calls while disconnected answer at once with nothing.
        Assert.False(client.ApplySettings(client.Settings).Succeeded);
        Assert.Equal(0, client.History.Read(TestProvider.Total, _clock.GetUtcNow().AddMinutes(-1), _clock.GetUtcNow(),
            TimeSpan.FromSeconds(1), new HistoryPoint[10]));

        _session.Provider.Set(TestProvider.Total, 66);
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer();
        Wait.Until(() => client.IsConnected, "the reconnect");
        Wait.Until(() => client.Latest.Get(TestProvider.Total).Raw == 66, "values after the reconnect");
        Assert.StartsWith("child (pid", client.Collector.Description, StringComparison.Ordinal);
        Wait.Until(() => _session.RequestCount(TestProvider.OnDemand) == 1, "the request restored");
        Wait.Until(() =>
        {
            lock (connection)
            {
                return connection.SequenceEqual([false, true]);
            }
        }, "ConnectionChanged false, true");
    }

    [Fact]
    public void Two_clients_share_one_collector()
    {
        _session.Run(1, TimeSpan.FromSeconds(1));
        var server = StartServer();
        using var first = Connect();
        using var second = Connect();
        Wait.Until(() => server.ClientCount == 2, "two clients");
        second.SetInteractive(false);
        Thread.Sleep(100);
        Assert.True(_session.Interactive);
        first.SetInteractive(false);
        Wait.Until(() => !_session.Interactive, "background when no client is interactive");

        _session.Provider.Set(TestProvider.Total, 77);
        _session.Run(1, TimeSpan.FromSeconds(1));
        Wait.Until(() => first.Latest.Get(TestProvider.Total).Raw == 77 && second.Latest.Get(TestProvider.Total).Raw == 77,
            "both clients get the frame");
    }
}
