using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Platform.MacOS.Network;
using Helm.Platform.MacOS.Processes;

namespace Helm.Platform.MacOS.Tests.Sockets;

/// <summary>
/// Pins the libproc socket mirrors to bsd/sys/proc_info.h (xnu main, LP64): the structs are declared sequentially, so
/// these offsets come from the runtime's layout and must agree with the hand-worked C layout in the comments.
/// socket_fdinfo is 792 bytes (gopsutil's darwin sizeof agrees).
/// </summary>
public sealed class SocketStructLayoutTests
{
    [Fact]
    public void Sizes_match_the_headers()
    {
        Assert.Equal(8, Unsafe.SizeOf<ProcFdInfo>());
        Assert.Equal(24, Unsafe.SizeOf<ProcFileInfo>());
        Assert.Equal(136, Unsafe.SizeOf<VinfoStat>());
        Assert.Equal(24, Unsafe.SizeOf<SockbufInfo>());
        Assert.Equal(16, Unsafe.SizeOf<In4In6Address>());
        Assert.Equal(12, Unsafe.SizeOf<InSockInfoV6>());
        Assert.Equal(80, Unsafe.SizeOf<InSockInfo>());
        Assert.Equal(120, Unsafe.SizeOf<TcpSockInfo>());
        Assert.Equal(528, Unsafe.SizeOf<SocketInfoProtocol>());
        Assert.Equal(768, Unsafe.SizeOf<SocketInfo>());
        Assert.Equal(792, Unsafe.SizeOf<SocketFdInfo>());
    }

    [Theory]
    [InlineData(nameof(VinfoStat.Inode), 8)]
    [InlineData(nameof(VinfoStat.Uid), 16)]
    [InlineData(nameof(VinfoStat.AccessTime), 24)]
    [InlineData(nameof(VinfoStat.Size), 88)]
    [InlineData(nameof(VinfoStat.BlockSize), 104)]
    [InlineData(nameof(VinfoStat.RawDevice), 116)]
    [InlineData(nameof(VinfoStat.Spare0), 120)]
    public void Vinfo_stat_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<VinfoStat>(field));

    [Theory]
    [InlineData(nameof(InSockInfo.ForeignPort), 0)]
    [InlineData(nameof(InSockInfo.LocalPort), 4)]
    [InlineData(nameof(InSockInfo.GenerationCount), 8)]
    [InlineData(nameof(InSockInfo.Flags), 16)]
    [InlineData(nameof(InSockInfo.VersionFlags), 24)]
    [InlineData(nameof(InSockInfo.IpTtl), 25)]
    [InlineData(nameof(InSockInfo.Reserved), 28)]
    [InlineData(nameof(InSockInfo.ForeignAddress), 32)]
    [InlineData(nameof(InSockInfo.LocalAddress), 48)]
    [InlineData(nameof(InSockInfo.V4), 64)]
    [InlineData(nameof(InSockInfo.V6), 68)]
    public void In_sockinfo_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<InSockInfo>(field));

    [Theory]
    [InlineData(nameof(TcpSockInfo.State), 80)]
    [InlineData(nameof(TcpSockInfo.MaximumSegmentSize), 100)]
    [InlineData(nameof(TcpSockInfo.ControlBlock), 112)]
    public void Tcp_sockinfo_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<TcpSockInfo>(field));

    [Theory]
    [InlineData(nameof(SocketInfo.Socket), 136)]
    [InlineData(nameof(SocketInfo.ControlBlock), 144)]
    [InlineData(nameof(SocketInfo.Type), 152)]
    [InlineData(nameof(SocketInfo.Protocol), 156)]
    [InlineData(nameof(SocketInfo.Family), 160)]
    [InlineData(nameof(SocketInfo.Options), 164)]
    [InlineData(nameof(SocketInfo.Error), 178)]
    [InlineData(nameof(SocketInfo.OutOfBandMark), 180)]
    [InlineData(nameof(SocketInfo.Receive), 184)]
    [InlineData(nameof(SocketInfo.Send), 208)]
    [InlineData(nameof(SocketInfo.Kind), 232)]
    [InlineData(nameof(SocketInfo.ProtocolInfo), 240)]
    public void Socket_info_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<SocketInfo>(field));

    [Fact]
    public void Socket_fdinfo_puts_socket_info_after_proc_fileinfo() =>
        Assert.Equal(24, (int)Marshal.OffsetOf<SocketFdInfo>(nameof(SocketFdInfo.Socket)));

    [Fact]
    public void Kinfo_proc_state_and_nice_offsets()
    {
        // extern_proc: p_un 0, p_vmspace 16, p_sigacts 24, p_flag 32, p_stat 36, p_pid 40, …, p_priority 240,
        // p_usrpri 241, p_nice 242, p_comm 243.
        Assert.Equal(36, (int)Marshal.OffsetOf<KinfoProc>(nameof(KinfoProc.Stat)));
        Assert.Equal(242, (int)Marshal.OffsetOf<KinfoProc>(nameof(KinfoProc.Nice)));
        Assert.Equal(243, (int)Marshal.OffsetOf<KinfoProc>(nameof(KinfoProc.Comm)));
    }

    [Theory]
    [InlineData(1u, ProcessStatus.Running)] // SIDL
    [InlineData(2u, ProcessStatus.Running)] // SRUN
    [InlineData(3u, ProcessStatus.Running)] // SSLEEP
    [InlineData(4u, ProcessStatus.Suspended)] // SSTOP
    [InlineData(5u, ProcessStatus.Zombie)] // SZOMB
    public void Process_states_map_to_the_contract(uint stat, ProcessStatus expected) =>
        Assert.Equal(expected, ProcBsdInfo.ToStatus(stat));

    [Fact]
    public void Ipv4_tcp_connection_parses_with_network_order_ports()
    {
        var info = Socket(MacSocketParser.AfInet, MacSocketParser.ProtocolTcp, SocketInfo.KindTcp,
            InSockInfo.IpV4, [192, 168, 1, 20], 51234, [93, 184, 216, 34], 443, tcpState: 4);

        Assert.True(MacSocketParser.TryParse(info, 321, out var connection));

        Assert.Equal(TransportProtocol.Tcp, connection!.Protocol);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 51234), connection.Local);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443), connection.Remote);
        Assert.Equal(ConnectionState.Established, connection.State);
        Assert.Equal(321, connection.ProcessId);
        Assert.Null(connection.ReceivedBytes);
    }

    [Fact]
    public void Ipv6_listener_and_unconnected_udp_have_no_remote()
    {
        var listener = Socket(MacSocketParser.AfInet6, MacSocketParser.ProtocolTcp, SocketInfo.KindTcp,
            InSockInfo.IpV6, IPAddress.IPv6Loopback.GetAddressBytes(), 8080, new byte[16], 0, tcpState: 1);
        Assert.True(MacSocketParser.TryParse(listener, 1, out var tcp));
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 8080), tcp!.Local);
        Assert.Null(tcp.Remote);
        Assert.Equal(ConnectionState.Listen, tcp.State);

        var udp = Socket(MacSocketParser.AfInet, MacSocketParser.ProtocolUdp, SocketInfo.KindInternet,
            InSockInfo.IpV4, [0, 0, 0, 0], 5353, [0, 0, 0, 0], 0, tcpState: 0);
        Assert.True(MacSocketParser.TryParse(udp, 2, out var datagram));
        Assert.Equal(TransportProtocol.Udp, datagram!.Protocol);
        Assert.Equal(ConnectionState.Bound, datagram.State);
        Assert.Null(datagram.Remote);
        Assert.Equal(5353, datagram.Local.Port);
    }

    [Fact]
    public void Non_internet_sockets_are_skipped()
    {
        const int afUnix = 1;
        const int kindUnix = 3;
        Assert.False(MacSocketParser.TryParse(Socket(afUnix, 0, kindUnix, 0, [0, 0, 0, 0], 0, [0, 0, 0, 0], 0, 0),
            1, out _));
        Assert.False(MacSocketParser.TryParse(Socket(MacSocketParser.AfInet, 1, SocketInfo.KindInternet,
            InSockInfo.IpV4, [0, 0, 0, 0], 0, [0, 0, 0, 0], 0, 0), 1, out _)); // ICMP
    }

    [Theory]
    [InlineData(0, ConnectionState.Closed)]
    [InlineData(1, ConnectionState.Listen)]
    [InlineData(2, ConnectionState.SynSent)]
    [InlineData(3, ConnectionState.SynReceived)]
    [InlineData(4, ConnectionState.Established)]
    [InlineData(5, ConnectionState.CloseWait)]
    [InlineData(6, ConnectionState.FinWait1)]
    [InlineData(7, ConnectionState.Closing)]
    [InlineData(8, ConnectionState.LastAck)]
    [InlineData(9, ConnectionState.FinWait2)]
    [InlineData(10, ConnectionState.TimeWait)]
    [InlineData(11, ConnectionState.Unknown)]
    public void Tcp_states_map_to_the_contract(int state, ConnectionState expected) =>
        Assert.Equal(expected, MacSocketParser.ToConnectionState(state));

    /// <summary>A socket_fdinfo filled the way the kernel does (ports in network order, IPv4 in the last word).</summary>
    private static SocketFdInfo Socket(int family, int protocol, int kind, byte versionFlags, byte[] local,
        ushort localPort, byte[] remote, ushort remotePort, int tcpState)
    {
        var info = new SocketFdInfo();
        info.Socket.Family = family;
        info.Socket.Protocol = protocol;
        info.Socket.Kind = kind;
        var tcp = new TcpSockInfo { State = tcpState };
        tcp.Internet.VersionFlags = versionFlags;
        tcp.Internet.LocalPort = BinaryPrimitives.ReverseEndianness(localPort);
        tcp.Internet.ForeignPort = BinaryPrimitives.ReverseEndianness(remotePort);
        tcp.Internet.LocalAddress = Address(local);
        tcp.Internet.ForeignAddress = Address(remote);
        var protocolBytes = MemoryMarshal.AsBytes(new Span<SocketInfoProtocol>(ref info.Socket.ProtocolInfo));
        MemoryMarshal.Write(protocolBytes, in tcp);
        return info;
    }

    private static In4In6Address Address(byte[] bytes)
    {
        var buffer = new byte[16];
        bytes.CopyTo(buffer, bytes.Length == 4 ? 12 : 0);
        return MemoryMarshal.Read<In4In6Address>(buffer);
    }
}
