using System.Net;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.Network;

public sealed class NetworkActivityRecorderTests : IDisposable
{
    private static readonly IPEndPoint Local = new(IPAddress.Parse("192.168.1.10"), 50_000);

    private readonly FakeTimeProvider _time = new();
    private readonly FakeConnections _connections = new();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "helm-core-tests", Guid.NewGuid().ToString("N"));
    private ProcessSnapshot _processes = ProcessSnapshot.Empty;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (IOException)
        {
            // A memory map may still hold the file for a moment; the OS cleans the temp folder.
        }
    }

    [Fact]
    public void Connections_are_logged_per_application_with_first_and_last_seen()
    {
        SetProcesses(Process(10, "C:\\APPS\\BROWSER.EXE", "browser.exe"), Process(20, "C:\\APPS\\GAME.EXE", "game.exe"));
        _connections.Set(
            Tcp(10, "93.184.216.34", 443),
            Tcp(10, "::ffff:93.184.216.34", 443),          // the same endpoint seen through a dual-stack socket
            Tcp(20, "2001:db8::1", 27015),
            Tcp(0, "10.0.0.1", 80),                        // no process: system
            Tcp(99, "10.0.0.2", 80),                       // a process the list does not know (yet): system
            new NetworkConnection(TransportProtocol.Tcp, Local, null, ConnectionState.Listen, 10),
            Tcp(10, "1.1.1.1", 443, ConnectionState.TimeWait),
            new NetworkConnection(TransportProtocol.Udp, Local, null, ConnectionState.Bound, 20),
            Tcp(10, "127.0.0.1", 5000),                     // local IPC, not network traffic
            Tcp(20, "::1", 5001),
            Tcp(20, "::ffff:127.0.0.1", 5002));
        using var recorder = Create();

        Assert.True(recorder.Scan());
        var start = _time.GetUtcNow();
        _time.AdvanceSeconds(10);
        _connections.Set(Tcp(10, "93.184.216.34", 443));
        recorder.Scan();

        var log = recorder.GetConnectionLog(DateTimeOffset.MinValue);
        Assert.Equal(4, log.Count);
        var browser = Assert.Single(log, static e => e.AppKey == "C:\\APPS\\BROWSER.EXE");
        Assert.Equal(("browser.exe", TransportProtocol.Tcp, "93.184.216.34", 443), (browser.Name, browser.Protocol,
            browser.RemoteAddress, browser.RemotePort));
        Assert.Equal(start, browser.FirstSeen);
        Assert.Equal(start.AddSeconds(10), browser.LastSeen);
        Assert.True(browser.IsOpen);
        Assert.Same(browser, log[0]);

        var game = Assert.Single(log, static e => e.AppKey == "C:\\APPS\\GAME.EXE");
        Assert.Equal("2001:db8::1", game.RemoteAddress);
        Assert.False(game.IsOpen);
        Assert.Equal(start, game.LastSeen);

        var system = log.Where(static e => e.AppKey == NetworkActivityRecorder.SystemAppKey).ToList();
        Assert.Equal(["10.0.0.1", "10.0.0.2"], system.Select(static e => e.RemoteAddress).Order());
        Assert.All(system, static e => Assert.Equal("System", e.Name));

        Assert.Single(recorder.GetConnectionLog(DateTimeOffset.MinValue, "C:\\APPS\\GAME.EXE"));
        Assert.Single(recorder.GetConnectionLog(start.AddSeconds(5)));

        var apps = recorder.GetApps(DateTimeOffset.MinValue);
        Assert.Equal(3, apps.Count);
        Assert.False(recorder.MeasuresTraffic);
        Assert.All(apps, static a => Assert.True(double.IsNaN(a.ReceivedBytes)));
        Assert.Equal(2, apps.Single(static a => a.AppKey == NetworkActivityRecorder.SystemAppKey).Connections);
    }

    [Fact]
    public void The_log_drops_the_entries_seen_longest_ago_at_its_cap()
    {
        SetProcesses(Process(10, "APP", "app"));
        using var recorder = Create(maxConnections: 10);
        for (var i = 0; i < 11; i++)
        {
            _connections.Set(Tcp(10, $"10.0.0.{i + 1}", 443));
            recorder.Scan();
            _time.AdvanceSeconds(1);
        }

        var log = recorder.GetConnectionLog(DateTimeOffset.MinValue);
        Assert.Equal(9, log.Count);
        Assert.DoesNotContain(log, static e => e.RemoteAddress is "10.0.0.1" or "10.0.0.2");
        Assert.Equal("10.0.0.11", log[0].RemoteAddress);
    }

    [Fact]
    public void Per_process_rates_are_recorded_per_application_and_summed_to_bytes()
    {
        using var recorder = Create();
        var start = _time.GetUtcNow();
        for (var i = 0; i < 6; i++)
        {
            SetProcesses(
                Process(10, "BROWSER", "browser", received: 1_000, sent: 100),
                Process(11, "BROWSER", "browser", received: 500, sent: double.NaN),
                Process(20, "IDLE", "idle", received: 0, sent: 0));
            recorder.Scan();
            _time.AdvanceSeconds(10);
        }

        Assert.True(recorder.MeasuresTraffic);
        Span<HistoryPoint> points = stackalloc HistoryPoint[16];
        var count = recorder.ReadTraffic("BROWSER", TrafficDirection.Receive, start, _time.GetUtcNow(),
            TimeSpan.FromSeconds(10), points);
        Assert.Equal(1_500, points[0].Average);
        Assert.True(count >= 6);
        recorder.ReadTraffic("BROWSER", TrafficDirection.Send, start, start, TimeSpan.FromSeconds(10), points);
        Assert.Equal(100, points[0].Average);

        // Never had traffic: no history taken from the others.
        Assert.Equal(0, recorder.ReadTraffic("IDLE", TrafficDirection.Receive, start, _time.GetUtcNow(),
            TimeSpan.FromSeconds(10), points));

        var browser = Assert.Single(recorder.GetApps(start));
        Assert.Equal("browser", browser.Name);
        // Six buckets of 10 s at 1,500 B/s (the newest bucket ends now).
        Assert.Equal(6 * 10 * 1_500, browser.ReceivedBytes, precision: 0);
        Assert.Equal(6 * 10 * 100, browser.SentBytes, precision: 0);
        Assert.Equal(0, browser.Connections);
    }

    [Fact]
    public void A_known_application_gets_zero_while_present_and_a_gap_once_gone()
    {
        using var recorder = Create();
        var start = _time.GetUtcNow();
        SetProcesses(Process(10, "APP", "app", received: 800, sent: 0));
        recorder.Scan();
        _time.AdvanceSeconds(10);
        SetProcesses(Process(10, "APP", "app", received: 0, sent: 0));
        recorder.Scan();
        _time.AdvanceSeconds(10);
        SetProcesses();
        recorder.Scan();

        Span<HistoryPoint> points = stackalloc HistoryPoint[8];
        var count = recorder.ReadTraffic("APP", TrafficDirection.Receive, start, _time.GetUtcNow(),
            TimeSpan.FromSeconds(10), points);
        Assert.Equal(3, count);
        Assert.Equal(800, points[0].Average);
        Assert.Equal(0, points[1].Average);
        Assert.True(points[2].IsGap);
    }

    [Fact]
    public void A_stale_process_list_measures_nothing()
    {
        using var recorder = Create();
        SetProcesses(Process(10, "APP", "app", received: 800, sent: 0));
        _time.AdvanceSeconds(300);
        recorder.Scan();

        Assert.False(recorder.MeasuresTraffic);
        Assert.Empty(recorder.GetApps(DateTimeOffset.MinValue));
    }

    [Fact]
    public void Socket_byte_counters_give_rates_when_processes_do_not_measure_traffic()
    {
        SetProcesses(Process(10, "APP", "app"));
        using var recorder = Create();
        var start = _time.GetUtcNow();
        _connections.Set(Tcp(10, "10.0.0.1", 443) with { ReceivedBytes = 1_000, SentBytes = 10 },
            Tcp(10, "127.0.0.1", 9000) with { ReceivedBytes = 0, SentBytes = 0 });
        recorder.Scan();
        _time.AdvanceSeconds(10);
        // Loopback bytes are local IPC, not network traffic: not counted.
        _connections.Set(Tcp(10, "10.0.0.1", 443) with { ReceivedBytes = 21_000, SentBytes = 110 },
            Tcp(10, "127.0.0.1", 9000) with { ReceivedBytes = 1_000_000, SentBytes = 1_000_000 });
        recorder.Scan();

        Assert.True(recorder.MeasuresTraffic);
        Span<HistoryPoint> points = stackalloc HistoryPoint[8];
        var count = recorder.ReadTraffic("APP", TrafficDirection.Receive, start, _time.GetUtcNow(),
            TimeSpan.FromSeconds(10), points);
        Assert.Equal(2_000, points[count - 1].Average);
        recorder.ReadTraffic("APP", TrafficDirection.Send, start, _time.GetUtcNow(), TimeSpan.FromSeconds(10), points);
        Assert.Equal(10, points[count - 1].Average);
    }

    [Fact]
    public void A_failing_connection_source_is_reported_and_scanning_goes_on()
    {
        using var recorder = Create();
        _connections.Throw = true;
        Assert.True(recorder.Scan());
        Assert.Contains("could not be listed", recorder.Diagnostic, StringComparison.Ordinal);

        _connections.Throw = false;
        recorder.Scan();
        Assert.Null(recorder.Diagnostic);
    }

    [Fact]
    public void Log_names_and_traffic_survive_a_restart()
    {
        var path = Path.Combine(_directory, NetworkActivityOptions.DefaultFileName);
        var start = _time.GetUtcNow();
        using (var recorder = Create(path))
        {
            SetProcesses(Process(10, "BROWSER", "browser", received: 2_000, sent: 0));
            _connections.Set(Tcp(10, "93.184.216.34", 443));
            recorder.Scan();
        }

        Assert.True(File.Exists(NetworkActivityOptions.LogPath(path)));
        SetProcesses();
        _connections.Set();
        using var reopened = Create(path);
        var entry = Assert.Single(reopened.GetConnectionLog(DateTimeOffset.MinValue));
        Assert.Equal(("BROWSER", "browser", "93.184.216.34", 443, start, start), (entry.AppKey, entry.Name,
            entry.RemoteAddress, entry.RemotePort, entry.FirstSeen, entry.LastSeen));
        Assert.False(entry.IsOpen);
        Span<HistoryPoint> points = stackalloc HistoryPoint[4];
        Assert.True(reopened.ReadTraffic("BROWSER", TrafficDirection.Receive, start, start, TimeSpan.FromSeconds(10),
            points) > 0);
        Assert.Equal(2_000, points[0].Average);
        Assert.Null(reopened.Diagnostic);
    }

    [Fact]
    public void A_damaged_log_is_reported_and_replaced()
    {
        var path = Path.Combine(_directory, NetworkActivityOptions.DefaultFileName);
        using (Create(path))
        {
        }

        File.WriteAllBytes(NetworkActivityOptions.LogPath(path), "HELMNACT\u0001\0\0\0garbage"u8.ToArray());
        using (var recorder = Create(path))
        {
            Assert.Contains("was not used", recorder.Diagnostic, StringComparison.Ordinal);
            SetProcesses(Process(10, "APP", "app"));
            _connections.Set(Tcp(10, "10.0.0.1", 443));
            recorder.Scan();
        }

        using var again = Create(path);
        Assert.Null(again.Diagnostic);
        Assert.Single(again.GetConnectionLog(DateTimeOffset.MinValue));
    }

    [Fact]
    public void Connections_that_are_merely_still_open_do_not_rewrite_the_log_every_minute()
    {
        // Review finding: every scan with one open connection counted as a change, so a full log (0.4 MB) was
        // rewritten and fsynced every minute, about 0.5 GB of writes a day.
        var path = Path.Combine(_directory, NetworkActivityOptions.DefaultFileName);
        var logPath = NetworkActivityOptions.LogPath(path);
        using var recorder = Create(path);
        SetProcesses(Process(10, "APP", "app"));
        _connections.Set(Tcp(10, "10.0.0.1", 443));
        recorder.Scan();
        Assert.True(File.Exists(logPath));
        File.Delete(logPath);

        var saves = 0;
        for (var minute = 1; minute < 15; minute++)
        {
            _time.AdvanceSeconds(60);
            SetProcesses(Process(10, "APP", "app"));
            recorder.Scan();
            if (File.Exists(logPath))
            {
                saves++;
                File.Delete(logPath);
            }
        }

        Assert.Equal(0, saves);

        // The last-seen times are saved at the slow cadence...
        _time.AdvanceSeconds(60);
        SetProcesses(Process(10, "APP", "app"));
        recorder.Scan();
        Assert.True(File.Exists(logPath));
        File.Delete(logPath);

        // ...and a new connection within a minute.
        _time.AdvanceSeconds(60);
        SetProcesses(Process(10, "APP", "app"));
        _connections.Set(Tcp(10, "10.0.0.1", 443), Tcp(10, "10.0.0.2", 443));
        recorder.Scan();
        Assert.True(File.Exists(logPath));

        // Flush writes the latest last-seen times whatever the cadence.
        File.Delete(logPath);
        _time.AdvanceSeconds(10);
        SetProcesses(Process(10, "APP", "app"));
        recorder.Scan();
        Assert.False(File.Exists(logPath));
        recorder.Flush();
        Assert.True(File.Exists(logPath));
    }

    [Fact]
    public void Entries_not_seen_for_longer_than_the_traffic_history_reaches_expire()
    {
        using var recorder = Create();
        SetProcesses(Process(10, "APP", "app"));
        _connections.Set(Tcp(10, "10.0.0.1", 443));
        recorder.Scan();

        // The default traffic tiers reach 24 h.
        _time.AdvanceSeconds(23 * 3600);
        SetProcesses(Process(10, "APP", "app"));
        _connections.Set(Tcp(10, "10.0.0.2", 443));
        recorder.Scan();
        Assert.Equal(2, recorder.GetConnectionLog(DateTimeOffset.MinValue).Count);

        _time.AdvanceSeconds(2 * 3600);
        SetProcesses(Process(10, "APP", "app"));
        recorder.Scan();
        Assert.Equal("10.0.0.2", Assert.Single(recorder.GetConnectionLog(DateTimeOffset.MinValue)).RemoteAddress);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(30)]
    public void Traffic_totals_and_graphs_cover_the_time_between_scans_sparser_than_the_finest_tier(int period)
    {
        // Review finding: one value per scan in 10 s buckets counted 20 s scans as half the traffic and 30 s scans as
        // a third, and the graph had a gap between every two scans.
        using var recorder = Create();
        var start = _time.GetUtcNow();
        for (var second = 0; second <= 600; second += period)
        {
            if (second > 0)
            {
                _time.AdvanceSeconds(period);
            }

            SetProcesses(Process(10, "APP", "app", received: 1_000, sent: 10));
            recorder.Scan();
        }

        var app = Assert.Single(recorder.GetApps(start));
        Assert.Equal(600_000, app.ReceivedBytes, precision: 0);
        Assert.Equal(6_000, app.SentBytes, precision: 0);

        var points = new HistoryPoint[128];
        var count = recorder.ReadTraffic("APP", TrafficDirection.Receive, start, _time.GetUtcNow(),
            TimeSpan.FromSeconds(10), points);
        Assert.Equal(61, count);
        Assert.All(points[..count], static p => Assert.Equal(1_000, p.Average));
    }

    [Fact]
    public void A_pause_longer_than_the_maximum_scan_gap_stays_a_gap()
    {
        using var recorder = Create();
        recorder.MaxScanGap = TimeSpan.FromMinutes(1);
        var start = _time.GetUtcNow();
        SetProcesses(Process(10, "APP", "app", received: 1_000, sent: 0));
        recorder.Scan();
        _time.AdvanceSeconds(120);
        SetProcesses(Process(10, "APP", "app", received: 1_000, sent: 0));
        recorder.Scan();

        var points = new HistoryPoint[32];
        var count = recorder.ReadTraffic("APP", TrafficDirection.Receive, start, _time.GetUtcNow(),
            TimeSpan.FromSeconds(10), points);
        Assert.Equal(13, count);
        Assert.False(points[0].IsGap);
        Assert.All(points[1..12], static p => Assert.True(p.IsGap));
        Assert.False(points[12].IsGap);
    }

    [Fact]
    public void A_failed_listing_does_not_mark_open_connections_as_closed()
    {
        using var recorder = Create();
        SetProcesses(Process(10, "APP", "app"));
        _connections.Set(Tcp(10, "10.0.0.1", 443));
        recorder.Scan();

        _connections.Throw = true;
        _time.AdvanceSeconds(10);
        recorder.Scan();
        Assert.True(Assert.Single(recorder.GetConnectionLog(DateTimeOffset.MinValue)).IsOpen);

        _connections.Throw = false;
        _connections.Set();
        _time.AdvanceSeconds(10);
        recorder.Scan();
        Assert.False(Assert.Single(recorder.GetConnectionLog(DateTimeOffset.MinValue)).IsOpen);
    }

    [Fact]
    public void A_stale_process_list_does_not_attribute_reused_pids_to_the_old_application()
    {
        using var recorder = Create();
        SetProcesses(Process(10, "C:\\OLD\\NOTEPAD.EXE", "notepad.exe"));
        _time.AdvanceSeconds(300);
        // Pid 10 belongs to some new process by now; the old list cannot say which.
        _connections.Set(Tcp(10, "10.0.0.1", 27015));
        recorder.Scan();

        Assert.Equal(NetworkActivityRecorder.SystemAppKey,
            Assert.Single(recorder.GetConnectionLog(DateTimeOffset.MinValue)).AppKey);
    }

    [Fact]
    public void The_latest_listing_is_offered_while_it_is_recent()
    {
        using var recorder = Create();
        Assert.Null(recorder.RecentConnections(TimeSpan.FromSeconds(2)));
        _connections.Set(Tcp(10, "10.0.0.1", 443));
        var listed = _connections.GetConnections();
        recorder.Scan();

        Assert.Same(listed, recorder.RecentConnections(TimeSpan.FromSeconds(2)));
        _time.AdvanceSeconds(3);
        Assert.Null(recorder.RecentConnections(TimeSpan.FromSeconds(2)));

        // A failed listing offers nothing new.
        _connections.Throw = true;
        recorder.Scan();
        Assert.Null(recorder.RecentConnections(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Encoding_round_trips_and_every_truncation_is_rejected()
    {
        var bytes = NetworkActivityFile.Encode(
            [new NetworkActivityFile.App("KEY", "name", "net/0123456789abcdef")],
            [new NetworkActivityFile.Entry(0, TransportProtocol.Udp, "::1", 53, 100, 200)]);
        var (apps, entries) = NetworkActivityFile.Decode(bytes);
        Assert.Equal("KEY", Assert.Single(apps).Key);
        Assert.Equal(new NetworkActivityFile.Entry(0, TransportProtocol.Udp, "::1", 53, 100, 200), Assert.Single(entries));

        for (var length = 0; length < bytes.Length; length++)
        {
            Assert.Throws<InvalidDataException>(() => NetworkActivityFile.Decode(bytes.AsSpan(0, length)));
        }

        var random = new Random(7);
        for (var i = 0; i < 2_000; i++)
        {
            var damaged = (byte[])bytes.Clone();
            damaged[random.Next(12, damaged.Length)] ^= (byte)(1 << random.Next(8));
            try
            {
                NetworkActivityFile.Decode(damaged);
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    private NetworkActivityRecorder Create(string? path = null, int maxConnections = 1000) =>
        new(new NetworkActivityOptions { FilePath = path, TimeProvider = _time, MaxConnections = maxConnections,
            MaxFileBytes = 1 << 20 }, _connections, () => _processes);

    private void SetProcesses(params ProcessInfo[] processes)
    {
        var fields = ProcessFields.CpuTime | (processes.Any(static p => p.Extended is not null) ? ProcessFields.Network : 0);
        _processes = new ProcessSnapshot(_time.GetUtcNow(), fields, processes);
    }

    private static ProcessInfo Process(int pid, string group, string name, double? received = null, double sent = 0) =>
        new(pid, 1, 1, name, null, null, group, 0, 0, 0, 1, 1, 0, 0,
            Extended: received is { } rx ? new ProcessExtendedInfo { NetworkReceiveRate = rx, NetworkSendRate = sent } : null);

    private static NetworkConnection Tcp(int pid, string address, int port,
        ConnectionState state = ConnectionState.Established) =>
        new(TransportProtocol.Tcp, Local, new IPEndPoint(IPAddress.Parse(address), port), state, pid);

    private sealed class FakeConnections : INetworkConnectionSource
    {
        private NetworkConnection[] _connections = [];

        public bool Throw { get; set; }

        public void Set(params NetworkConnection[] connections) => _connections = connections;

        public IReadOnlyList<NetworkConnection> GetConnections() =>
            Throw ? throw new InvalidOperationException("denied") : _connections;
    }
}
