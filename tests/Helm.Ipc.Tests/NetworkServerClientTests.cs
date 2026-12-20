using System.Net;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Ipc.Client;
using Helm.Ipc.Server;
using Helm.Runtime;

namespace Helm.Ipc.Tests;

/// <summary>Connections, network activity and the firewall through a real collector socket.</summary>
public sealed class NetworkServerClientTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 11, 9, 0, 0, TimeSpan.Zero));
    private readonly TestSession _session;
    private readonly List<IDisposable> _owned = [];

    public NetworkServerClientTests() => _session = new TestSession(_clock);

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

    private void StartServer(bool acceptChanges = true, bool systemWide = false, bool privileged = true)
    {
        var server = new CollectorServer(_session, new CollectorServerOptions
        {
            SocketPath = SocketPath,
            Role = systemWide ? "service" : "child",
            AcceptChanges = acceptChanges,
            SystemWide = systemWide,
            IsPrivileged = privileged,
        });
        server.Start();
        _owned.Add(server);
    }

    private RemoteSession Connect()
    {
        var client = RemoteSession.Connect(new RemoteSessionOptions
        {
            SocketPath = SocketPath,
            Reconnect = false,
            TimeProvider = _clock,
            CallTimeout = TimeSpan.FromSeconds(5),
        });
        _owned.Add(client);
        return client;
    }

    [Fact]
    public void Without_network_features_the_client_gets_not_available()
    {
        StartServer();
        IHelmSession client = Connect();

        Assert.Null(client.GetConnections());
        Assert.Null(client.GetFirewall());
        Assert.Null(client.GetFirewallRules());
        Assert.Null(client.GetBlockedConnections(DateTimeOffset.MinValue));
        Assert.False(client.NetworkActivity.MeasuresTraffic);
        Assert.Empty(client.NetworkActivity.GetApps(DateTimeOffset.MinValue));
        Assert.Empty(client.NetworkActivity.GetConnectionLog(DateTimeOffset.MinValue));
        Assert.Equal(0, client.NetworkActivity.ReadTraffic("app", TrafficDirection.Receive, DateTimeOffset.MinValue,
            DateTimeOffset.MaxValue, TimeSpan.FromSeconds(10), new HistoryPoint[4]));
    }

    [Fact]
    public void Connections_and_firewall_reads_go_through_the_collector()
    {
        _session.ConnectionList = NetworkCodecTests.SampleConnections();
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, true, ["note"]);
        _session.FirewallRuleList = [new FirewallRule("r1", "rule", true, FirewallDirection.Inbound, FirewallAction.Allow,
            null, "TCP", "22", null, false)];
        _session.BlockedList = [new BlockedConnection(_clock.GetUtcNow(), FirewallDirection.Inbound, TransportProtocol.Udp,
            null, new IPEndPoint(IPAddress.Parse("10.0.0.9"), 137), 0, null)];
        StartServer();
        IHelmSession client = Connect();

        Assert.Equal(_session.ConnectionList, client.GetConnections());
        var firewall = client.GetFirewall()!;
        Assert.True(firewall.CanModify);
        Assert.Equal(["note"], firewall.Notes);
        Assert.Equal(_session.FirewallRuleList, client.GetFirewallRules());
        var since = _clock.GetUtcNow().AddHours(-1);
        Assert.Equal(_session.BlockedList, client.GetBlockedConnections(since));
        Assert.Contains("blocked since " + since.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            _session.FirewallCalls);
    }

    [Fact]
    public void A_user_collector_changes_the_firewall_for_its_user()
    {
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, false, []);
        StartServer();
        IHelmSession client = Connect();

        Assert.True(client.TryBlockProgram("C:\\game.exe", FirewallDirection.Outbound, out var failure));
        Assert.Null(failure);
        Assert.False(client.TryBlockProgram("C:\\denied.exe", FirewallDirection.Inbound, out failure));
        Assert.Equal("The requested operation requires elevation.", failure);
        Assert.True(client.TryRemoveFirewallRule("r1", out _));
        Assert.Equal(["block Outbound C:\\game.exe", "block Inbound C:\\denied.exe", "remove r1"], _session.FirewallCalls);
    }

    [Fact]
    public void A_read_only_system_collector_refuses_firewall_changes_and_says_so()
    {
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, false, ["note"]);
        StartServer(acceptChanges: false);
        IHelmSession client = Connect();

        var firewall = client.GetFirewall()!;
        Assert.False(firewall.CanModify);
        Assert.Equal(2, firewall.Notes.Count);
        Assert.Contains("does not accept changes", firewall.Notes[1], StringComparison.Ordinal);
        Assert.False(client.TryBlockProgram("C:\\game.exe", FirewallDirection.Outbound, out var failure));
        Assert.Contains("does not accept changes", failure, StringComparison.Ordinal);
        Assert.False(client.TryRemoveFirewallRule("r1", out failure));
        Assert.Contains("does not accept changes", failure, StringComparison.Ordinal);
        Assert.Empty(_session.FirewallCalls);
    }

    [Fact]
    public void A_system_collector_without_administrator_rights_offers_no_firewall_changes()
    {
        // Review finding: a service under LocalService advertised firewall changes whose elevation prompt nobody can
        // see (session 0), so a change waited for minutes and then failed.
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, false, ["one prompt per change"]);
        StartServer(acceptChanges: true, systemWide: true, privileged: false);
        IHelmSession client = Connect();

        var firewall = client.GetFirewall()!;
        Assert.False(firewall.CanModify);
        Assert.Contains("without administrator rights", firewall.Notes[^1], StringComparison.Ordinal);
        Assert.False(client.TryBlockProgram("C:\\game.exe", FirewallDirection.Outbound, out var failure));
        Assert.Contains("without administrator rights", failure, StringComparison.Ordinal);
        Assert.False(client.TryRemoveFirewallRule("r1", out failure));
        Assert.Contains("without administrator rights", failure, StringComparison.Ordinal);
        Assert.Empty(_session.FirewallCalls);
    }

    [Fact]
    public void A_user_collector_without_administrator_rights_still_offers_firewall_changes()
    {
        // A user's collector runs in the user's session, where the platform can show the elevation prompt.
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, false, []);
        StartServer(acceptChanges: true, systemWide: false, privileged: false);
        IHelmSession client = Connect();

        Assert.True(client.GetFirewall()!.CanModify);
        Assert.True(client.TryBlockProgram("C:\\game.exe", FirewallDirection.Outbound, out _));
    }

    [Fact]
    public void A_system_collector_changes_the_firewall_only_for_an_administrator()
    {
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, false, []);
        StartServer(acceptChanges: true, systemWide: true, privileged: true);
        IHelmSession client = Connect();

        // The test process is the client: elevated (or root) or not decides.
        var administrator = Environment.IsPrivilegedProcess;
        Assert.Equal(administrator, client.GetFirewall()!.CanModify);
        var ok = client.TryBlockProgram("C:\\game.exe", FirewallDirection.Outbound, out var failure);
        Assert.Equal(administrator, ok);
        if (!administrator)
        {
            Assert.Contains("only an elevated administrator", failure, StringComparison.Ordinal);
            Assert.Empty(_session.FirewallCalls);
        }
    }

    [Fact]
    public async Task A_slow_request_does_not_hold_up_the_clients_other_requests_and_their_number_is_limited()
    {
        _session.ConnectionList = NetworkCodecTests.SampleConnections();
        _session.FirewallState = new FirewallInfo("Test firewall", true, true, false, []);
        StartServer();
        var client = Connect();
        _session.SlowCallsMayReturn.Reset();

        var slow = Enumerable.Range(0, ServerClient.MaxSlowRequests)
            .Select(_ => Task.Run(() => client.GetConnections())).ToArray();
        Wait.Until(() => _session.ConnectionCallsWaiting == ServerClient.MaxSlowRequests, "the slow requests in progress");
        // Answered while the slow ones wait; one slow request more is refused at once (busy), not queued.
        Assert.Equal("Test firewall", client.GetFirewall()!.Name);
        var started = DateTime.UtcNow;
        Assert.Null(client.GetConnections());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));

        _session.SlowCallsMayReturn.Set();
        var results = await Task.WhenAll(slow).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(results, result => Assert.Equal(_session.ConnectionList, result));
        Assert.NotNull(client.GetConnections());
    }

    [Fact]
    public void Network_activity_reads_match_the_collectors_recorder_exactly()
    {
        var connections = new FakeConnections();
        var processes = ProcessSnapshot.Empty;
        var recorder = new NetworkActivityRecorder(new NetworkActivityOptions
        {
            TimeProvider = _clock,
            Tiers = [new HistoryTier(TimeSpan.FromSeconds(10), 60), new HistoryTier(TimeSpan.FromMinutes(2), 30)],
            MaxFileBytes = 1 << 20,
        }, connections, () => processes);
        _session.Activity = recorder;

        // 40 minutes of scans every 10 s: both tiers hold data.
        var random = new Random(3);
        for (var i = 0; i < 240; i++)
        {
            processes = Snapshot(random.Next(0, 5_000), random.Next(0, 300));
            connections.Set(Connection(10, $"10.0.0.{1 + (i % 7)}", 443));
            recorder.Scan();
            _clock.Advance(TimeSpan.FromSeconds(10));
        }

        StartServer();
        IHelmSession client = Connect();
        var activity = client.NetworkActivity;
        Assert.True(activity.MeasuresTraffic);

        var since = _clock.GetUtcNow().AddMinutes(-30);
        Assert.Equal(recorder.GetApps(since), activity.GetApps(since));
        Assert.Equal(recorder.GetConnectionLog(since, "BROWSER"), activity.GetConnectionLog(since, "BROWSER"));
        Assert.Equal(7, activity.GetConnectionLog(DateTimeOffset.MinValue).Count);

        AssertSameTraffic(recorder, activity, "BROWSER", seed: 1);
        Assert.Equal(0, activity.ReadTraffic("NOBODY", TrafficDirection.Receive, since, _clock.GetUtcNow(),
            TimeSpan.FromSeconds(10), new HistoryPoint[8]));

        // New scans and frames: the client's traffic cache follows.
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 4; i++)
            {
                processes = Snapshot(random.Next(0, 5_000), random.Next(0, 300));
                recorder.Scan();
                _clock.Advance(TimeSpan.FromSeconds(10));
            }

            var sequence = client.Latest.Sequence;
            _session.Run(1, TimeSpan.Zero);
            Wait.Until(() => client.Latest.Sequence > sequence, "a frame");
            Wait.Until(() => SameNewest(recorder, activity), "the newest traffic bucket");
            AssertSameTraffic(recorder, activity, "BROWSER", seed: 10 + round);
        }

        ProcessSnapshot Snapshot(double received, double sent) => new(_clock.GetUtcNow(), ProcessFields.Network,
        [
            new ProcessInfo(10, 1, 1, "browser", null, null, "BROWSER", 0, 0, 0, 1, 1, 0, 0,
                Extended: new ProcessExtendedInfo { NetworkReceiveRate = received, NetworkSendRate = sent }),
        ]);
    }

    private bool SameNewest(NetworkActivityRecorder recorder, INetworkActivity activity)
    {
        var now = _clock.GetUtcNow();
        var expected = new HistoryPoint[4];
        var actual = new HistoryPoint[4];
        var e = recorder.ReadTraffic("BROWSER", TrafficDirection.Receive, now.AddSeconds(-20), now, TimeSpan.FromSeconds(10), expected);
        var a = activity.ReadTraffic("BROWSER", TrafficDirection.Receive, now.AddSeconds(-20), now, TimeSpan.FromSeconds(10), actual);
        return e == a && expected.AsSpan(0, e).SequenceEqual(actual.AsSpan(0, a));
    }

    private void AssertSameTraffic(NetworkActivityRecorder recorder, INetworkActivity activity, string app, int seed)
    {
        var now = _clock.GetUtcNow();
        var random = new Random(seed);
        var expected = new HistoryPoint[200];
        var actual = new HistoryPoint[200];
        for (var i = 0; i < 200; i++)
        {
            var from = TimeSpan.FromSeconds(random.NextDouble() * 3_600);
            var to = from * random.NextDouble();
            var resolution = TimeSpan.FromSeconds(Math.Max(0.5, (from - to).TotalSeconds * random.NextDouble() * 2));
            var direction = i % 2 == 0 ? TrafficDirection.Receive : TrafficDirection.Send;
            var e = recorder.ReadTraffic(app, direction, now - from, now - to, resolution, expected);
            var a = activity.ReadTraffic(app, direction, now - from, now - to, resolution, actual);
            Assert.True(e == a, $"count {a} != {e} for [{from}, {to}] at {resolution}");
            for (var p = 0; p < e; p++)
            {
                Assert.True(Same(expected[p], actual[p]), $"point {p}: {actual[p]} != {expected[p]}");
            }
        }

        static bool Same(HistoryPoint a, HistoryPoint b) => a.Time == b.Time &&
            BitConverter.DoubleToInt64Bits(a.Min) == BitConverter.DoubleToInt64Bits(b.Min) &&
            BitConverter.DoubleToInt64Bits(a.Average) == BitConverter.DoubleToInt64Bits(b.Average) &&
            BitConverter.DoubleToInt64Bits(a.Max) == BitConverter.DoubleToInt64Bits(b.Max);
    }

    private static NetworkConnection Connection(int pid, string address, int port) =>
        new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Parse("192.168.1.10"), 50_000),
            new IPEndPoint(IPAddress.Parse(address), port), ConnectionState.Established, pid);

    private sealed class FakeConnections : INetworkConnectionSource
    {
        private NetworkConnection[] _connections = [];

        public void Set(params NetworkConnection[] connections) => _connections = connections;

        public IReadOnlyList<NetworkConnection> GetConnections() => _connections;
    }
}
