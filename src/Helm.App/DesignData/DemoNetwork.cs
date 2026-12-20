using System.Net;
using Helm.App.ViewModels.Network;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.DesignData;

/// <param name="MeasuresTraffic">Per-app byte counts are measured (false: as on Windows without elevation).</param>
/// <param name="ListsConnections">Sockets can be listed (false: a platform without connection listing).</param>
/// <param name="HasFirewall">HELM can see a firewall at all.</param>
/// <param name="CanListBlocked">Blocked connections can be listed (false: Windows without elevation).</param>
public sealed record DemoNetworkOptions(bool MeasuresTraffic = true, bool ListsConnections = true,
    bool HasFirewall = true, bool CanListBlocked = true);

/// <summary>
/// The demo machine's network (Analyze → Network activity): the applications of <see cref="SyntheticProcesses"/>
/// talking to a fixed set of remote hosts, their traffic as computed history, a connection log reaching back a day,
/// and a firewall with a few rules, one HELM block rule and recently blocked connections. Host names come from a fixed
/// table, so the demo never asks the real DNS about synthetic addresses.
/// </summary>
public sealed class DemoNetwork
{
    private const double KiB = 1024;

    private static readonly IPAddress Local = IPAddress.Parse("192.168.1.10");

    // Name (as SyntheticProcesses), main pid, receive and send base rate in bytes per second, noise seed.
    private static readonly (string Name, int Pid, double Receive, double Send, int Seed)[] Apps =
    [
        ("Steam", 8120, 1400 * KiB, 14 * KiB, 61),
        ("Firefox", 5302, 380 * KiB, 36 * KiB, 62),
        ("dotnet", 30314, 150 * KiB, 5 * KiB, 63),
        ("git", 41822, 85 * KiB, 12 * KiB, 64),
        ("Unity Editor", 27416, 28 * KiB, 9 * KiB, 65),
        ("Rider", 18636, 22 * KiB, 6 * KiB, 66),
        ("sshd", 1012, 3 * KiB, 21 * KiB, 67),
        ("dockerd", 1122, 7 * KiB, 2 * KiB, 68),
        ("Bitwarden", 9204, 1.2 * KiB, 0.6 * KiB, 69),
        ("NetworkManager", 904, 0.3 * KiB, 0.2 * KiB, 70),
    ];

    /// <summary>Remote hosts of the demo and their reverse-DNS names (null: no PTR record).</summary>
    private static readonly Dictionary<string, string?> HostNames = new(StringComparer.Ordinal)
    {
        ["142.250.185.78"] = "fra16s48-in-f14.1e100.net",
        ["151.101.1.140"] = "reddit.map.fastly.net",
        ["140.82.112.4"] = "lb-140-82-112-4-iad.github.com",
        ["140.82.112.3"] = "lb-140-82-112-3-iad.github.com",
        ["104.16.132.229"] = null,
        ["155.133.248.39"] = "ext1-fra1.steamserver.net",
        ["23.215.0.136"] = "a23-215-0-136.deploy.static.akamaitechnologies.com",
        ["52.84.150.42"] = "server-52-84-150-42.fra56.r.cloudfront.net",
        ["152.199.4.33"] = "cs1.wpc.v0cdn.net",
        ["104.18.14.101"] = null,
        ["35.186.224.25"] = "25.224.186.35.bc.googleusercontent.com",
        ["192.168.1.23"] = "laptop.fritz.box",
        ["192.168.1.1"] = "fritz.box",
        ["45.83.64.12"] = null,
        ["185.199.108.133"] = "cdn-185-199-108-133.github.com",
        ["13.107.42.14"] = null,
    };

    private readonly SyntheticSignals _signals;
    private readonly TimeProvider _time;
    private readonly bool _windows;

    public DemoNetwork(SyntheticSignals signals, TimeProvider time, bool windows, DemoNetworkOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(time);
        _signals = signals;
        _time = time;
        _windows = windows;
        Options = options ?? new DemoNetworkOptions();
        var activity = new DemoNetworkActivity(this);
        Activity = activity;
        Connections = Options.ListsConnections ? new DemoConnections() : null;
        Firewall = Options.HasFirewall ? new DemoFirewall(this) : null;
        HostNameResolver = new DemoHostNames();
    }

    public DemoNetworkOptions Options { get; }

    public INetworkActivity Activity { get; }

    /// <summary>Current sockets, or null when the demo plays a platform that cannot list them.</summary>
    public INetworkConnectionSource? Connections { get; }

    /// <summary>The demo firewall (a <see cref="DemoFirewall"/>), or null when the demo plays a machine without one.</summary>
    public IFirewall? Firewall { get; }

    /// <summary>Reverse DNS of the demo's addresses from a fixed table.</summary>
    public IHostNameResolver HostNameResolver { get; }

    /// <summary>The group key <see cref="SyntheticProcesses"/> gives an application (its name, upper-cased).</summary>
    public static string AppKeyOf(string name) => name.ToUpperInvariant();

    /// <summary>The executable path <see cref="SyntheticProcesses"/> gives an application.</summary>
    public static string ProgramOf(string name) => "/usr/bin/" + name;

    /// <summary>Receive or send rate of a demo application at an age before the anchor, in bytes per second.</summary>
    internal static double Rate(int app, TrafficDirection direction, double age)
    {
        var (_, _, receive, send, seed) = Apps[app];
        var noise = SyntheticSignals.Noise(age / (direction == TrafficDirection.Receive ? 9 : 13),
            seed * 3 + (int)direction);
        return (direction == TrafficDirection.Receive ? receive : send) * (0.15 + 1.6 * noise * noise);
    }

    /// <summary>
    /// The process list with per-process network rates on each application's main process, as a platform that
    /// measures them reports it. A list that already carries network values is returned unchanged.
    /// </summary>
    public ProcessSnapshot AddProcessTraffic(ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!Options.MeasuresTraffic || (snapshot.Fields & ProcessFields.Network) != 0)
        {
            return snapshot;
        }

        var age = _signals.AgeOf(snapshot.Time);
        var processes = new ProcessInfo[snapshot.Processes.Count];
        for (var i = 0; i < processes.Length; i++)
        {
            var process = snapshot.Processes[i];
            var app = Array.FindIndex(Apps, a => a.Pid == process.ProcessId);
            processes[i] = process with
            {
                Extended = (process.Extended ?? new ProcessExtendedInfo()) with
                {
                    NetworkReceiveRate = app >= 0 ? Rate(app, TrafficDirection.Receive, age) : 0,
                    NetworkSendRate = app >= 0 ? Rate(app, TrafficDirection.Send, age) : 0,
                },
            };
        }

        return new ProcessSnapshot(snapshot.Time, snapshot.Fields | ProcessFields.Network, processes);
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    private static IPEndPoint Endpoint(string address, int port) => new(IPAddress.Parse(address), port);

    private static IPEndPoint LocalPort(int port) => new(Local, port);

    /// <summary>The demo's current sockets: established, listening and bound UDP, one without a known process.</summary>
    private static List<NetworkConnection> CurrentConnections(bool bytes)
    {
        ulong? Bytes(double kib) => bytes ? (ulong)(kib * KiB) : null;
        NetworkConnection Tcp(int pid, int localPort, string remote, int remotePort, ConnectionState state,
            double receivedKib, double sentKib) =>
            new(TransportProtocol.Tcp, LocalPort(localPort), Endpoint(remote, remotePort), state, pid,
                state == ConnectionState.Established ? Bytes(receivedKib) : null,
                state == ConnectionState.Established ? Bytes(sentKib) : null);

        return
        [
            Tcp(5302, 51204, "142.250.185.78", 443, ConnectionState.Established, 18_400, 920),
            Tcp(5302, 51212, "151.101.1.140", 443, ConnectionState.Established, 6_120, 410),
            Tcp(5302, 51230, "140.82.112.4", 443, ConnectionState.Established, 2_840, 188),
            Tcp(5302, 51244, "104.16.132.229", 443, ConnectionState.TimeWait, 0, 0),
            new(TransportProtocol.Udp, LocalPort(60122), Endpoint("142.250.185.78", 443), ConnectionState.Bound, 5302),
            Tcp(8120, 51301, "155.133.248.39", 27017, ConnectionState.Established, 412_000, 3_100),
            Tcp(8120, 51318, "23.215.0.136", 443, ConnectionState.Established, 96_500, 640),
            new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Any, 27036), null, ConnectionState.Listen, 8120),
            Tcp(18636, 51402, "52.84.150.42", 443, ConnectionState.Established, 1_210, 330),
            new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Loopback, 63342), null, ConnectionState.Listen, 18636),
            Tcp(30314, 51466, "152.199.4.33", 443, ConnectionState.CloseWait, 0, 0),
            Tcp(41822, 51480, "140.82.112.3", 443, ConnectionState.Established, 7_900, 1_140),
            new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Any, 22), null, ConnectionState.Listen, 1012),
            new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.IPv6Any, 22), null, ConnectionState.Listen, 1012),
            new(TransportProtocol.Tcp, LocalPort(22), Endpoint("192.168.1.23", 51544), ConnectionState.Established,
                1012, Bytes(310), Bytes(2_260)),
            new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.IPv6Any, 8080), null, ConnectionState.Listen, 1122),
            Tcp(9204, 51522, "104.18.14.101", 443, ConnectionState.Established, 48, 21),
            new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Loopback, 56001),
                new IPEndPoint(IPAddress.Loopback, 56002), ConnectionState.Established, 27416, Bytes(5_400), Bytes(5_100)),
            Tcp(27416, 51560, "35.186.224.25", 443, ConnectionState.SynSent, 0, 0),
            new(TransportProtocol.Udp, new IPEndPoint(IPAddress.Any, 68), null, ConnectionState.Bound, 904),
            new(TransportProtocol.Udp, new IPEndPoint(IPAddress.Any, 5353), null, ConnectionState.Bound, 0),
        ];
    }

    /// <summary>
    /// The connection log: every remote endpoint of the current sockets (still open) plus endpoints seen earlier in
    /// the day (closed), by application.
    /// </summary>
    private List<ConnectionLogEntry> Log()
    {
        var now = Now;
        var entries = new List<ConnectionLogEntry>();
        foreach (var connection in CurrentConnections(bytes: false))
        {
            var app = Array.FindIndex(Apps, a => a.Pid == connection.ProcessId);
            if (connection.Remote is not { } remote || app < 0)
            {
                continue;
            }

            var name = Apps[app].Name;
            var opened = TimeSpan.FromMinutes(3 + 47 * SyntheticSignals.Hash(remote.Port + connection.Local.Port));
            entries.Add(new ConnectionLogEntry(AppKeyOf(name), name, connection.Protocol, remote.Address.ToString(),
                remote.Port, now - opened, now, IsOpen: true));
        }

        (string App, string Remote, int Port, double FirstHours, double LastHours)[] past =
        [
            ("Firefox", "185.199.108.133", 443, 5.5, 5.2),
            ("Firefox", "13.107.42.14", 443, 20.1, 19.8),
            ("Firefox", "151.101.1.140", 80, 0.9, 0.85),
            ("Steam", "155.133.248.39", 27018, 11.0, 2.4),
            ("git", "185.199.108.133", 443, 1.6, 1.58),
            ("dotnet", "13.107.42.14", 443, 3.2, 3.1),
            ("Rider", "52.84.150.42", 80, 22.5, 22.4),
            ("Bitwarden", "104.18.14.101", 80, 8.0, 7.9),
            ("NetworkManager", "192.168.1.1", 67, 23.0, 0.5),
        ];
        foreach (var (app, remote, port, first, last) in past)
        {
            entries.Add(new ConnectionLogEntry(AppKeyOf(app), app, port == 67 ? TransportProtocol.Udp : TransportProtocol.Tcp,
                remote, port, now - TimeSpan.FromHours(first), now - TimeSpan.FromHours(last), IsOpen: false));
        }

        entries.Sort(static (a, b) => b.LastSeen.CompareTo(a.LastSeen));
        return entries;
    }

    private sealed class DemoConnections : INetworkConnectionSource
    {
        public IReadOnlyList<NetworkConnection> GetConnections() => CurrentConnections(bytes: true);
    }

    /// <summary>Per-app history computed from the demo rates, like <see cref="SyntheticHistory"/> does for sensors.</summary>
    private sealed class DemoNetworkActivity : INetworkActivity
    {
        private readonly DemoNetwork _network;
        private readonly SyntheticHistory _history;

        public DemoNetworkActivity(DemoNetwork network)
        {
            _network = network;
            var series = new List<(SensorId, Func<double, double>)>();
            for (var app = 0; app < Apps.Length; app++)
            {
                var index = app;
                series.Add((SeriesId(AppKeyOf(Apps[app].Name), TrafficDirection.Receive),
                    age => Rate(index, TrafficDirection.Receive, age)));
                series.Add((SeriesId(AppKeyOf(Apps[app].Name), TrafficDirection.Send),
                    age => Rate(index, TrafficDirection.Send, age)));
            }

            // The activity history keeps the process history's tiers (10 s and 2 min at the defaults).
            _history = new SyntheticHistory(network._signals, network._time, series,
                ProcessHistoryOptions.TiersFor(ProcessHistoryOptions.DefaultTiers));
        }

        public bool MeasuresTraffic => _network.Options.MeasuresTraffic;

        public IReadOnlyList<AppTraffic> GetApps(DateTimeOffset since)
        {
            var now = _network.Now;
            var log = _network.Log();
            var apps = new List<AppTraffic>(Apps.Length);
            foreach (var (name, _, _, _, _) in Apps)
            {
                var key = AppKeyOf(name);
                var remotes = log.Where(e => e.AppKey == key && e.LastSeen >= since)
                    .Select(static e => (e.RemoteAddress, e.RemotePort)).Distinct().Count();
                var received = MeasuresTraffic ? Bytes(key, TrafficDirection.Receive, since, now) : double.NaN;
                var sent = MeasuresTraffic ? Bytes(key, TrafficDirection.Send, since, now) : double.NaN;
                apps.Add(new AppTraffic(key, name, received, sent, remotes));
            }

            // Busiest first; without byte counts, the most remote endpoints first.
            return MeasuresTraffic
                ? [.. apps.OrderByDescending(static a => a.ReceivedBytes + a.SentBytes)]
                : [.. apps.OrderByDescending(static a => a.Connections)];
        }

        public IReadOnlyList<ConnectionLogEntry> GetConnectionLog(DateTimeOffset since, string? appKey = null) =>
            [.. _network.Log().Where(e => e.LastSeen >= since && (appKey is null || e.AppKey == appKey))];

        public int ReadTraffic(string appKey, TrafficDirection direction, DateTimeOffset oldest, DateTimeOffset newest,
            TimeSpan resolution, Span<HistoryPoint> destination) =>
            MeasuresTraffic ? _history.Read(SeriesId(appKey, direction), oldest, newest, resolution, destination) : 0;

        /// <summary>Bytes over a range: the coarse buckets' averages times their length.</summary>
        private double Bytes(string key, TrafficDirection direction, DateTimeOffset since, DateTimeOffset now)
        {
            var coarse = _history.Tiers[^1].Resolution;
            Span<HistoryPoint> points = stackalloc HistoryPoint[800];
            var count = _history.Read(SeriesId(key, direction), since, now, coarse, points);
            double total = 0;
            for (var i = 0; i < count; i++)
            {
                var start = points[i].Time < since ? since : points[i].Time;
                var end = points[i].Time + coarse > now ? now : points[i].Time + coarse;
                total += points[i].Average * Math.Max(0, (end - start).TotalSeconds);
            }

            return total;
        }

        private static SensorId SeriesId(string appKey, TrafficDirection direction) =>
            new("demo-traffic/" + (direction == TrafficDirection.Receive ? "rx/" : "tx/") + appKey);
    }

    private sealed class DemoHostNames : IHostNameResolver
    {
        public Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellation) =>
            Task.FromResult(HostNames.TryGetValue(address.ToString(), out var name) ? name : null);
    }

    /// <summary>
    /// The demo firewall: Windows Defender Firewall on Windows, nftables elsewhere. Block rules HELM adds appear in the
    /// rule list and can be removed again; two programs refuse (as a declined administrator prompt would), so the
    /// failure message can be seen. Thread-safe.
    /// </summary>
    public sealed class DemoFirewall : IFirewall
    {
        private readonly Lock _lock = new();
        private readonly DemoNetwork _network;
        private readonly List<FirewallRule> _rules;
        private int _next = 2;

        internal DemoFirewall(DemoNetwork network)
        {
            _network = network;
            var windows = network._windows;
            _rules =
            [
                new("{demo-1}", windows ? "Core Networking - DNS (UDP-Out)" : "allow dns out", true,
                    FirewallDirection.Outbound, FirewallAction.Allow, null, "UDP", null, null, false),
                new("{demo-2}", "Steam", true, FirewallDirection.Inbound, FirewallAction.Allow, ProgramOf("Steam"),
                    "TCP", "27036", null, false),
                new("{demo-3}", "Firefox (TCP-In)", true, FirewallDirection.Inbound, FirewallAction.Allow,
                    ProgramOf("Firefox"), "TCP", null, null, false),
                new("{demo-4}", windows ? "File and Printer Sharing (SMB-In)" : "allow smb in", false,
                    FirewallDirection.Inbound, FirewallAction.Allow, null, "TCP", "445", "LocalSubnet", false),
                new("{demo-5}", windows ? "Remote Desktop - User Mode (TCP-In)" : "allow ssh in", true,
                    FirewallDirection.Inbound, FirewallAction.Allow, null, "TCP", windows ? "3389" : "22", null, false),
                new("helm-1", "HELM block · Unity Editor (outbound)", true, FirewallDirection.Outbound,
                    FirewallAction.Block, ProgramOf("Unity Editor"), "Any", null, null, true),
            ];
        }

        /// <summary>A failure every block and remove reports (tests); null lets them succeed.</summary>
        public string? FailWith { get; set; }

        /// <summary>Every <see cref="TryBlockProgram"/> call: program and direction.</summary>
        public List<(string Program, FirewallDirection Direction)> BlockCalls { get; } = [];

        /// <summary>Every <see cref="TryRemoveRule"/> call.</summary>
        public List<string> RemoveCalls { get; } = [];

        public FirewallInfo GetInfo()
        {
            var windows = _network._windows;
            var canList = _network.Options.CanListBlocked;
            return new FirewallInfo(windows ? "Windows Defender Firewall" : "nftables", true, CanModify: true,
                canList,
                canList
                    ? ["Demo mode: the rules and blocked connections are synthetic."]
                    : [windows
                        ? "Listing blocked connections needs HELM running as administrator (or the HELM service) and " +
                          "auditing of Filtering Platform connections."
                        : "Listing blocked connections needs root and a logging rule in the HELM table."]);
        }

        public IReadOnlyList<FirewallRule> GetRules()
        {
            lock (_lock)
            {
                return [.. _rules];
            }
        }

        public IReadOnlyList<BlockedConnection> GetBlockedConnections(DateTimeOffset since)
        {
            if (!_network.Options.CanListBlocked)
            {
                return [];
            }

            var now = _network.Now;
            var unity = ProgramOf("Unity Editor");
            BlockedConnection[] all =
            [
                new(now - TimeSpan.FromSeconds(42), FirewallDirection.Outbound, TransportProtocol.Tcp,
                    LocalPort(51560), Endpoint("35.186.224.25", 443), 27416, unity),
                new(now - TimeSpan.FromMinutes(4), FirewallDirection.Inbound, TransportProtocol.Tcp,
                    LocalPort(3389), Endpoint("45.83.64.12", 50122), 0, null),
                new(now - TimeSpan.FromMinutes(11), FirewallDirection.Outbound, TransportProtocol.Tcp,
                    LocalPort(51511), Endpoint("35.186.224.25", 443), 27416, unity),
                new(now - TimeSpan.FromMinutes(38), FirewallDirection.Outbound, TransportProtocol.Udp,
                    LocalPort(61022), Endpoint("35.186.224.25", 443), 27416, unity),
                new(now - TimeSpan.FromHours(3), FirewallDirection.Inbound, TransportProtocol.Tcp,
                    LocalPort(445), Endpoint("45.83.64.12", 40998), 0, null),
            ];
            return [.. all.Where(b => b.Time >= since)];
        }

        public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(program);
            lock (_lock)
            {
                BlockCalls.Add((program, direction));
                if (FailWith is { } fail)
                {
                    failure = fail;
                    return false;
                }

                if (program.EndsWith("/sshd", StringComparison.Ordinal) ||
                    program.EndsWith("/NetworkManager", StringComparison.Ordinal))
                {
                    failure = "The requested operation requires elevation. (Demo: this one refuses, as a declined " +
                        "administrator prompt would.)";
                    return false;
                }

                var name = Path.GetFileName(program);
                _rules.Add(new FirewallRule("helm-" + _next++.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "HELM block · " + name + (direction == FirewallDirection.Outbound ? " (outbound)" : " (inbound)"),
                    true, direction, FirewallAction.Block, program, "Any", null, null, true));
                failure = null;
                return true;
            }
        }

        public bool TryRemoveRule(string id, out string? failure)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            lock (_lock)
            {
                RemoveCalls.Add(id);
                if (FailWith is { } fail)
                {
                    failure = fail;
                    return false;
                }

                var index = _rules.FindIndex(r => r.Id == id);
                if (index < 0 || !_rules[index].CreatedByHelm)
                {
                    failure = index < 0 ? "The rule does not exist." : "HELM removes only rules it created.";
                    return false;
                }

                _rules.RemoveAt(index);
                failure = null;
                return true;
            }
        }
    }
}
