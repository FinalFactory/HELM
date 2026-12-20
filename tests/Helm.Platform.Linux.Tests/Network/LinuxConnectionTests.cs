using System.Diagnostics;
using System.Net;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Platform.Linux.Network;
using Helm.Platform.Linux.Processes;
using Helm.Platform.Linux.Tests.Gpu;
using Helm.Platform.Linux.Tests.Processes;

namespace Helm.Platform.Linux.Tests.Network;

/// <summary>
/// The connection list and per-process traffic against captured <c>/proc/net</c> files (Docker, kernel 6.18:
/// <c>nc</c> listeners on 127.0.0.1:5555 and [::1]:5556 with one client each, a connected UDP pair on 5557) and
/// descriptor tables written as files.
/// </summary>
public sealed class LinuxConnectionTests
{
    [Fact]
    public void Proc_net_files_parse_into_sockets()
    {
        var sockets = new List<RawSocket>();
        ProcNetParser.Parse(Fixture("proc-net-tcp.txt"), TransportProtocol.Tcp, RawSocket.FamilyInet, sockets);

        Assert.Equal(6, sockets.Count);
        var listener = sockets[0];
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 5555), listener.LocalEndPoint());
        Assert.Null(listener.RemoteEndPoint());
        Assert.Equal(ConnectionState.Listen, RawSocket.ToConnectionState(TransportProtocol.Tcp, listener.State));
        Assert.Equal(446638UL, listener.Inode);
        Assert.Equal(0u, listener.UserId);
        Assert.False(listener.HasBytes);

        var client = sockets[1];
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 55036), client.LocalEndPoint());
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 5555), client.RemoteEndPoint());
        Assert.Equal(455734UL, client.Inode);

        var timeWait = sockets[2];
        Assert.Equal(new IPEndPoint(IPAddress.Parse("172.17.0.2"), 0xDEEA), timeWait.LocalEndPoint());
        Assert.Equal(new IPEndPoint(IPAddress.Parse("91.189.91.81"), 80), timeWait.RemoteEndPoint());
        Assert.Equal(ConnectionState.TimeWait, RawSocket.ToConnectionState(TransportProtocol.Tcp, timeWait.State));
        Assert.Equal(0UL, timeWait.Inode);

        sockets.Clear();
        ProcNetParser.Parse(Fixture("proc-net-tcp6.txt"), TransportProtocol.Tcp, RawSocket.FamilyInet6, sockets);
        Assert.Equal(3, sockets.Count);
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 5556), sockets[0].LocalEndPoint());
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 0x9900), sockets[1].RemoteEndPoint());

        sockets.Clear();
        ProcNetParser.Parse(Fixture("proc-net-udp.txt"), TransportProtocol.Udp, RawSocket.FamilyInet, sockets);
        Assert.Equal(2, sockets.Count);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 5557), sockets[0].LocalEndPoint());
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 0x9953), sockets[0].RemoteEndPoint());
        Assert.Equal(433111UL, sockets[0].Inode);

        sockets.Clear();
        ProcNetParser.Parse(Fixture("proc-net-udp6.txt"), TransportProtocol.Udp, RawSocket.FamilyInet6, sockets);
        Assert.Empty(sockets);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   0: 0100007F:15B3")]
    [InlineData("   0: 0100007F15B3 00000000:0000 0A 00000000:00000000 00:00000000 00000000 0 0 1")]
    [InlineData("   0: 0100007F:15B3 00000000:0000 XX 00000000:00000000 00:00000000 00000000 0 0 1")]
    [InlineData("   0: 0100007F:1FFFF 00000000:0000 0A 00000000:00000000 00:00000000 00000000 0 0 1")]
    [InlineData("   0  0100007F:15B3 00000000:0000 0A 00000000:00000000 00:00000000 00000000 0 0 1")]
    public void Malformed_proc_net_lines_are_skipped(string line) =>
        Assert.False(ProcNetParser.TryParseLine(System.Text.Encoding.ASCII.GetBytes(line), TransportProtocol.Tcp,
            RawSocket.FamilyInet, out _));

    [Fact]
    public void Connections_carry_their_owning_process_when_its_descriptors_are_readable()
    {
        using var tree = NetworkTree();
        using var index = LinuxProcessGpuSourceTests.CreateIndex(tree, Stopwatch.GetTimestamp);
        using var source = new LinuxConnectionSource(new LinuxSocketTable(tree.Options.ProcRoot, useNetlink: false),
            index);

        var connections = source.GetConnections();

        Assert.Equal(11, connections.Count);
        var listener = connections.Single(c => c.State == ConnectionState.Listen && c.Local.Port == 5555);
        Assert.Equal(1, listener.ProcessId);
        Assert.Null(listener.ReceivedBytes); // /proc/net has no counters: unknown, not 0.
        Assert.Equal(8, connections.Single(c => c.Local.Port == 55036).ProcessId);
        Assert.Equal(1, connections.Single(c => c.Local.Port == 5555 && c.Remote is not null).ProcessId);
        Assert.Equal(10, connections.Single(c => c.Protocol == TransportProtocol.Udp && c.Local.Port == 5557)
            .ProcessId);
        // Time-wait sockets belong to nobody any more; the IPv6 pair's owners are not in the tree.
        Assert.All(connections.Where(c => c.State == ConnectionState.TimeWait), c => Assert.Equal(0, c.ProcessId));
        Assert.All(connections.Where(c => c.Local.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6),
            c => Assert.Equal(0, c.ProcessId));
    }

    [Fact]
    public void A_socket_opened_after_the_scan_is_found_by_a_throttled_owner_search()
    {
        using var tree = NetworkTree();
        var now = Start;
        using var index = LinuxProcessGpuSourceTests.CreateIndex(tree, () => now);
        var socket = Socket(inode: 900, uid: 0, received: 10, sent: 20);
        var dump = new List<RawSocket>();
        using var source = new LinuxProcessNetworkSource(list =>
        {
            list.Clear();
            list.AddRange(dump);
            return true;
        }, null, index);
        var metrics = new Dictionary<int, ProcessMetrics>();

        Assert.True(source.Read(metrics));
        var scans = index.ScanCount;

        // A new socket in an already scanned process (12): unknown owner, so the changed tables are read again.
        tree.Write("proc/12/fd/9", "socket:[900]");
        dump.Add(socket);
        now += Stopwatch.Frequency;
        Assert.True(source.Read(metrics));
        Assert.True(index.ScanCount > scans);
        Assert.Equal(10UL, metrics[12].NetworkReceivedBytes);

        // Another one 1 s later: owner searches are throttled (5 s), so it waits; its bytes are not lost.
        scans = index.ScanCount;
        tree.Write("proc/12/fd/10", "socket:[901]");
        dump.Add(Socket(inode: 901, uid: 0, received: 5, sent: 0));
        now += Stopwatch.Frequency;
        Assert.True(source.Read(metrics));
        Assert.Equal(scans, index.ScanCount);
        Assert.Equal(10UL, metrics[12].NetworkReceivedBytes);

        now += 10 * Stopwatch.Frequency;
        Assert.True(source.Read(metrics));
        Assert.Equal(15UL, metrics[12].NetworkReceivedBytes);

        // A socket nobody holds (a kernel socket) stays unknown and does not cause a rescan every time.
        dump.Add(Socket(inode: 999, uid: 0, received: 1, sent: 1));
        now += 11 * Stopwatch.Frequency;
        Assert.True(source.Read(metrics));
        scans = index.ScanCount;
        now += 11 * Stopwatch.Frequency;
        Assert.True(source.Read(metrics));
        Assert.Equal(scans, index.ScanCount);
    }

    [Fact]
    public void Traffic_accumulates_per_process_and_survives_closed_sockets()
    {
        using var tree = NetworkTree();
        var now = Start;
        using var index = LinuxProcessGpuSourceTests.CreateIndex(tree, () => now, userId: 1000);
        var dump = new List<RawSocket>
        {
            Socket(inode: 446639, uid: 1000, received: 1000, sent: 500), // owned by 1
            Socket(inode: 455734, uid: 1000, received: 10, sent: 20), // owned by 8
            Socket(inode: 777, uid: 0, received: 99, sent: 99), // root's: cannot be attributed unprivileged
        };
        using var source = new LinuxProcessNetworkSource(list =>
        {
            list.Clear();
            list.AddRange(dump);
            return true;
        }, null, index);
        var metrics = new Dictionary<int, ProcessMetrics>();

        Assert.Equal(ProcessFields.Network, source.Fields);
        Assert.True(source.Read(metrics));
        var scans = index.ScanCount;

        Assert.Equal(1000UL, metrics[1].NetworkReceivedBytes);
        Assert.Equal(500UL, metrics[1].NetworkSentBytes);
        Assert.Equal(10UL, metrics[8].NetworkReceivedBytes);
        Assert.True(double.IsNaN(metrics[1].GpuPercent));
        // Readable but without traffic: 0. No descriptor table (11): unknown, absent.
        Assert.Equal(0UL, metrics[12].NetworkReceivedBytes);
        Assert.DoesNotContain(11, metrics.Keys);

        // 1's socket grows; 8's socket closes (its last bytes stay counted, totals never shrink).
        dump[0] = Socket(inode: 446639, uid: 1000, received: 1500, sent: 700);
        dump.RemoveAt(1);
        now += Stopwatch.Frequency;
        Assert.True(source.Read(metrics));

        Assert.Equal(1500UL, metrics[1].NetworkReceivedBytes);
        Assert.Equal(700UL, metrics[1].NetworkSentBytes);
        Assert.Equal(10UL, metrics[8].NetworkReceivedBytes);
        Assert.Equal(20UL, metrics[8].NetworkSentBytes);
        // The root socket is not this user's to resolve: no rescan for it.
        Assert.Equal(scans, index.ScanCount);
    }

    [Fact]
    public void A_socket_whose_owner_is_unknown_for_a_read_is_not_counted_twice()
    {
        using var tree = NetworkTree();
        tree.Write("proc/8/fd/0", "/dev/null");
        var now = Start;
        using var index = LinuxProcessGpuSourceTests.CreateIndex(tree, () => now);
        var dump = new List<RawSocket> { Socket(inode: 446639, uid: 0, received: 1000, sent: 0) };
        using var source = new LinuxProcessNetworkSource(list =>
        {
            list.Clear();
            list.AddRange(dump);
            return true;
        }, null, index);
        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.True(source.Read(metrics));
        Assert.Equal(1000UL, metrics[1].NetworkReceivedBytes);

        // 8 gets a copy of the socket (fork, SCM_RIGHTS) and becomes its recorded owner: only the growth moves.
        tree.Write("proc/8/fd/5", "socket:[446639]");
        now += 6 * Stopwatch.Frequency;
        dump[0] = Socket(inode: 446639, uid: 0, received: 1100, sent: 0);
        Assert.True(source.Read(metrics));
        Assert.Equal(1100UL, metrics[1].NetworkReceivedBytes + metrics[8].NetworkReceivedBytes);

        // 8 closes its copy: the owner entry goes while 1 still holds the socket but is not rescanned yet.
        File.Delete(tree.PathOf("proc/8/fd/5"));
        now += 6 * Stopwatch.Frequency;
        dump[0] = Socket(inode: 446639, uid: 0, received: 1200, sent: 0);
        Assert.True(source.Read(metrics));

        // 1 is rescanned (maximum age) and owns it again: the 200 bytes since the last counted read are added once.
        now += 6 * 60 * Stopwatch.Frequency;
        dump[0] = Socket(inode: 446639, uid: 0, received: 1300, sent: 0);
        Assert.True(source.Read(metrics));

        Assert.Equal(1300UL, metrics[1].NetworkReceivedBytes + metrics[8].NetworkReceivedBytes);
        Assert.Equal(100UL, metrics[8].NetworkReceivedBytes);
    }

    [Fact]
    public void A_reused_pid_starts_from_zero()
    {
        using var tree = NetworkTree();
        var now = Start;
        using var index = LinuxProcessGpuSourceTests.CreateIndex(tree, () => now);
        var dump = new List<RawSocket> { Socket(inode: 446639, uid: 0, received: 1000, sent: 500) };
        using var source = new LinuxProcessNetworkSource(list =>
        {
            list.Clear();
            list.AddRange(dump);
            return true;
        }, null, index);
        var metrics = new Dictionary<int, ProcessMetrics>();
        Assert.True(source.Read(metrics));
        Assert.Equal(1000UL, metrics[1].NetworkReceivedBytes);

        // pid 1 is now another process (new start time) with a new socket; noticed at its next rescan.
        tree.Write("proc/1/stat", File.ReadAllText(tree.PathOf("proc/1/stat"))
            .Replace(" 5581230 ", " 6000000 ", StringComparison.Ordinal));
        tree.Write("proc/1/fd/3", "socket:[5000]");
        tree.Write("proc/1/fd/9", "/dev/null"); // A new process: its table differs (here: in size).
        dump[0] = Socket(inode: 5000, uid: 0, received: 7, sent: 3);
        now += 60 * Stopwatch.Frequency;
        Assert.True(source.Read(metrics));

        Assert.Equal(7UL, metrics[1].NetworkReceivedBytes);
        Assert.Equal(3UL, metrics[1].NetworkSentBytes);
    }

    [Fact]
    public void Processes_in_another_network_namespace_are_unknown()
    {
        using var tree = NetworkTree();
        tree.Write("proc/self/ns/net", "net:[4026531840]");
        tree.Write("proc/1/ns/net", "net:[4026531840]");
        tree.Write("proc/8/ns/net", "net:[4026532999]"); // A container.
        using var index = LinuxProcessGpuSourceTests.CreateIndex(tree, () => Start);
        using var source = new LinuxProcessNetworkSource(list => true, null, index);
        var metrics = new Dictionary<int, ProcessMetrics>();

        Assert.True(source.Read(metrics));

        Assert.Equal(4026531840UL, index.OwnNetworkNamespace);
        Assert.Contains(1, metrics.Keys);
        Assert.DoesNotContain(8, metrics.Keys);
        Assert.Contains(10, metrics.Keys); // No ns link readable: assumed to share it.
    }

    [Theory]
    [InlineData("socket:[455734]", true, 455734UL)]
    [InlineData("socket:[]", false, 0UL)]
    [InlineData("socket:[12", false, 0UL)]
    [InlineData("pipe:[12]", false, 0UL)]
    [InlineData("anon_inode:[eventfd]", false, 0UL)]
    public void Socket_links_give_the_inode(string target, bool expected, ulong inode)
    {
        Assert.Equal(expected, DescriptorTarget.TryParseSocketInode(System.Text.Encoding.ASCII.GetBytes(target),
            out var parsed));
        Assert.Equal(inode, parsed);
    }

    private const long Start = 1_000_000;

    private static RawSocket Socket(ulong inode, uint uid, ulong received, ulong sent) => new()
    {
        Protocol = TransportProtocol.Tcp,
        Family = RawSocket.FamilyInet,
        State = 1,
        Inode = inode,
        UserId = uid,
        HasBytes = true,
        BytesReceived = received,
        BytesSent = sent,
    };

    /// <summary>
    /// The captured process tree with the captured socket files and descriptor tables: 1 holds the 5555 listener and
    /// its accepted connection, 8 the client, 10 one end of the UDP pair, 12 nothing, 11 no readable table.
    /// </summary>
    private static ProcessFixture NetworkTree()
    {
        var tree = ProcessFixture.CopyOfCaptured();
        foreach (var name in (ReadOnlySpan<string>)["tcp", "tcp6", "udp", "udp6"])
        {
            tree.Write("proc/net/" + name, System.Text.Encoding.ASCII.GetString(Fixture($"proc-net-{name}.txt")));
        }

        tree.Write("proc/1/fd/0", "/dev/null");
        tree.Write("proc/1/fd/3", "socket:[446638]");
        tree.Write("proc/1/fd/4", "socket:[446639]");
        tree.Write("proc/8/fd/3", "socket:[455734]");
        tree.Write("proc/10/fd/3", "socket:[433111]");
        tree.Write("proc/12/fd/0", "/dev/null");
        Directory.CreateDirectory(tree.PathOf("proc/15/fd"));
        return tree;
    }

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "network", name));
}
