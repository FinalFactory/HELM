using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Network;
using Helm.Platform.Windows.Network;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Network;

[SupportedOSPlatform("windows")]
public sealed class WindowsConnectionSourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Layouts_match_the_sdk()
    {
        // MSVC against tcpmib.h / tcpestats.h of SDK 10.0.26100: MIB_TCP6ROW is 52 bytes with State first,
        // TCP_ESTATS_DATA_ROD_v0 96 bytes with DataBytesOut at 0 and DataBytesIn at 16.
        Assert.Equal(52, Unsafe.SizeOf<MibTcp6Row>());
        Assert.Equal(0, Marshal.OffsetOf<MibTcp6Row>(nameof(MibTcp6Row.State)));
        Assert.Equal(20, Marshal.OffsetOf<MibTcp6Row>(nameof(MibTcp6Row.LocalScopeId)));
        Assert.Equal(24, Marshal.OffsetOf<MibTcp6Row>(nameof(MibTcp6Row.LocalPort)));
        Assert.Equal(48, Marshal.OffsetOf<MibTcp6Row>(nameof(MibTcp6Row.RemotePort)));
        Assert.Equal(96, Unsafe.SizeOf<TcpEstatsDataRod>());
        Assert.Equal(0, Marshal.OffsetOf<TcpEstatsDataRod>(nameof(TcpEstatsDataRod.DataBytesOut)));
        Assert.Equal(16, Marshal.OffsetOf<TcpEstatsDataRod>(nameof(TcpEstatsDataRod.DataBytesIn)));
    }

    [Fact]
    public void Parses_ipv4_tcp_rows_with_network_order_ports()
    {
        var table = Table(2, Tcp4RowSize);
        var row = table.AsSpan(4);
        Tcp4(row, state: 5, [192, 168, 1, 10], 50_000, [140, 82, 112, 3], 443, pid: 1234);
        Tcp4(row[Tcp4RowSize..], state: 2, [0, 0, 0, 0], 135, [0, 0, 0, 0], 0, pid: 4);
        var list = new List<NetworkConnection>();

        WindowsConnectionSource.ParseTcp4(table, list);

        Assert.Equal(2, list.Count);
        Assert.Equal(new NetworkConnection(TransportProtocol.Tcp, IPEndPoint.Parse("192.168.1.10:50000"),
            IPEndPoint.Parse("140.82.112.3:443"), ConnectionState.Established, 1234), list[0]);
        Assert.Equal(new NetworkConnection(TransportProtocol.Tcp, IPEndPoint.Parse("0.0.0.0:135"), null,
            ConnectionState.Listen, 4), list[1]);
    }

    [Fact]
    public void Parses_ipv6_tcp_rows_with_scope_ids()
    {
        var table = Table(1, Tcp6RowSize);
        var row = table.AsSpan(4);
        IPAddress.Parse("fe80::1").GetAddressBytes().CopyTo(row);
        BinaryPrimitives.WriteUInt32LittleEndian(row[16..], 7);
        BinaryPrimitives.WriteUInt16BigEndian(row[20..], 5353);
        IPAddress.Parse("2001:db8::2").GetAddressBytes().CopyTo(row[24..]);
        BinaryPrimitives.WriteUInt16BigEndian(row[44..], 8443);
        BinaryPrimitives.WriteUInt32LittleEndian(row[48..], 11); // TIME_WAIT
        BinaryPrimitives.WriteUInt32LittleEndian(row[52..], 0);
        var list = new List<NetworkConnection>();

        WindowsConnectionSource.ParseTcp6(table, list);

        var connection = Assert.Single(list);
        Assert.Equal(IPAddress.Parse("fe80::1%7"), connection.Local.Address);
        Assert.Equal(5353, connection.Local.Port);
        Assert.Equal(IPEndPoint.Parse("[2001:db8::2]:8443"), connection.Remote);
        Assert.Equal(ConnectionState.TimeWait, connection.State);
        Assert.Equal(0, connection.ProcessId);
        Assert.Null(connection.ReceivedBytes);
    }

    [Fact]
    public void Parses_udp_rows_as_bound_without_remote()
    {
        var v4 = Table(1, Udp4RowSize);
        new byte[] { 127, 0, 0, 1 }.CopyTo(v4, 4);
        BinaryPrimitives.WriteUInt16BigEndian(v4.AsSpan(8), 53);
        BinaryPrimitives.WriteUInt32LittleEndian(v4.AsSpan(12), 900);
        var v6 = Table(1, Udp6RowSize);
        IPAddress.IPv6Any.GetAddressBytes().CopyTo(v6, 4);
        BinaryPrimitives.WriteUInt16BigEndian(v6.AsSpan(24), 5355);
        BinaryPrimitives.WriteUInt32LittleEndian(v6.AsSpan(28), 901);
        var list = new List<NetworkConnection>();

        WindowsConnectionSource.ParseUdp4(v4, list);
        WindowsConnectionSource.ParseUdp6(v6, list);

        Assert.Equal(new NetworkConnection(TransportProtocol.Udp, IPEndPoint.Parse("127.0.0.1:53"), null,
            ConnectionState.Bound, 900), list[0]);
        Assert.Equal(new NetworkConnection(TransportProtocol.Udp, IPEndPoint.Parse("[::]:5355"), null,
            ConnectionState.Bound, 901), list[1]);
    }

    [Fact]
    public void A_count_larger_than_the_buffer_only_parses_the_rows_that_fit()
    {
        var table = Table(1, Udp4RowSize);
        BinaryPrimitives.WriteUInt32LittleEndian(table, 1000);
        var list = new List<NetworkConnection>();
        WindowsConnectionSource.ParseUdp4(table, list);
        Assert.Single(list);
        WindowsConnectionSource.ParseUdp4(table.AsSpan(0, 2), list);
        Assert.Single(list);
    }

    [Theory]
    [InlineData(1u, ConnectionState.Closed)]
    [InlineData(2u, ConnectionState.Listen)]
    [InlineData(3u, ConnectionState.SynSent)]
    [InlineData(4u, ConnectionState.SynReceived)]
    [InlineData(5u, ConnectionState.Established)]
    [InlineData(6u, ConnectionState.FinWait1)]
    [InlineData(7u, ConnectionState.FinWait2)]
    [InlineData(8u, ConnectionState.CloseWait)]
    [InlineData(9u, ConnectionState.Closing)]
    [InlineData(10u, ConnectionState.LastAck)]
    [InlineData(11u, ConnectionState.TimeWait)]
    [InlineData(12u, ConnectionState.Closed)]
    [InlineData(0u, ConnectionState.Unknown)]
    [InlineData(99u, ConnectionState.Unknown)]
    public void Maps_tcp_states(uint state, ConnectionState expected) =>
        Assert.Equal(expected, WindowsConnectionSource.ToState(state));

    [WindowsFact]
    public async Task Lists_this_process_listeners_connections_and_udp_sockets()
    {
        using var listener4 = new TcpListener(IPAddress.Loopback, 0);
        using var listener6 = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener4.Start();
        listener6.Start();
        using var client4 = new TcpClient(AddressFamily.InterNetwork);
        using var client6 = new TcpClient(AddressFamily.InterNetworkV6);
        await client4.ConnectAsync((IPEndPoint)listener4.LocalEndpoint);
        await client6.ConnectAsync((IPEndPoint)listener6.LocalEndpoint);
        using var server4 = await listener4.AcceptTcpClientAsync();
        using var server6 = await listener6.AcceptTcpClientAsync();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        var source = new WindowsConnectionSource(measureBytes: Environment.IsPrivilegedProcess);
        _ = source.GetConnections();
        var stopwatch = Stopwatch.StartNew();
        var connections = source.GetConnections();
        stopwatch.Stop();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{connections.Count} sockets ({connections.Count(c => c.Protocol == TransportProtocol.Tcp)} TCP, " +
            $"{connections.Count(c => c.State == ConnectionState.Established)} established, " +
            $"{connections.Select(c => c.ProcessId).Distinct().Count()} processes) in {stopwatch.Elapsed.TotalMilliseconds:F2} ms"));

        var self = Environment.ProcessId;
        var port4 = ((IPEndPoint)listener4.LocalEndpoint).Port;
        var port6 = ((IPEndPoint)listener6.LocalEndpoint).Port;
        Assert.Contains(connections, c => c.ProcessId == self && c.State == ConnectionState.Listen &&
            c.Local.Port == port4 && c.Remote is null && c.Local.Address.Equals(IPAddress.Loopback));
        Assert.Contains(connections, c => c.ProcessId == self && c.State == ConnectionState.Listen &&
            c.Local.Port == port6 && c.Local.Address.Equals(IPAddress.IPv6Loopback));
        Assert.Contains(connections, c => c.ProcessId == self && c.State == ConnectionState.Established &&
            c.Remote?.Port == port4 && c.Local.Equals(client4.Client.LocalEndPoint));
        Assert.Contains(connections, c => c.ProcessId == self && c.State == ConnectionState.Established &&
            c.Local.Port == port4 && c.Remote!.Equals(client4.Client.LocalEndPoint));
        Assert.Contains(connections, c => c.ProcessId == self && c.State == ConnectionState.Established &&
            c.Remote?.Port == port6);
        Assert.Contains(connections, c => c.ProcessId == self && c.Protocol == TransportProtocol.Udp &&
            c.Local.Equals(udp.Client.LocalEndPoint) && c.State == ConnectionState.Bound);
        if (!Environment.IsPrivilegedProcess)
        {
            Assert.All(connections, c => Assert.Null(c.ReceivedBytes));
        }

        // Other processes' sockets carry their pid without elevation (svchost's RPC endpoint mapper on 135).
        Assert.Contains(connections, c => c.State == ConnectionState.Listen && c.Local.Port == 135 && c.ProcessId > 4);
    }

    [WindowsFact]
    public async Task Extended_statistics_without_elevation_report_their_result()
    {
        // Documents what the EStats calls do for an unelevated caller; HELM only uses them when elevated.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var server = await listener.AcceptTcpClientAsync();
        var local = (IPEndPoint)client.Client.LocalEndPoint!;
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        var (get, enabled, set) = Probe(local, remote);
        output.WriteLine($"elevated {Environment.IsPrivilegedProcess}: Get = {get}, collection enabled {enabled}, Set = {set}");
        if (!Environment.IsPrivilegedProcess)
        {
            Assert.NotEqual(0u, set); // switching collection on needs administrator rights
        }
    }

    private static unsafe (uint Get, byte Enabled, uint Set) Probe(IPEndPoint local, IPEndPoint remote)
    {
        var row = stackalloc byte[20];
        new Span<byte>(row, 20).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(row, 4), 5);
        local.Address.GetAddressBytes().CopyTo(new Span<byte>(row + 4, 4));
        BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(row + 8, 2), (ushort)local.Port);
        remote.Address.GetAddressBytes().CopyTo(new Span<byte>(row + 12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(row + 16, 2), (ushort)remote.Port);
        byte enabled = 0;
        TcpEstatsDataRod rod;
        var get = GetPerTcpConnectionEStats(row, TcpConnectionEstatsData, &enabled, 0, 1, null, 0, 0, (byte*)&rod, 0,
            (uint)sizeof(TcpEstatsDataRod));
        byte enable = 1;
        var set = SetPerTcpConnectionEStats(row, TcpConnectionEstatsData, &enable, 0, 1, 0);
        return (get, enabled, set);
    }

    private static byte[] Table(int rows, int rowSize)
    {
        var table = new byte[TableRowsOffset + (rows * rowSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(table, (uint)rows);
        return table;
    }

    private static void Tcp4(Span<byte> row, uint state, byte[] local, ushort localPort, byte[] remote,
        ushort remotePort, uint pid)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(row, state);
        local.CopyTo(row[4..]);
        BinaryPrimitives.WriteUInt16BigEndian(row[8..], localPort);
        remote.CopyTo(row[12..]);
        BinaryPrimitives.WriteUInt16BigEndian(row[16..], remotePort);
        BinaryPrimitives.WriteUInt32LittleEndian(row[20..], pid);
    }
}
