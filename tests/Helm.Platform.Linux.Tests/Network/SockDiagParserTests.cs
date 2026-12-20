using System.Buffers.Binary;
using System.Net;
using Helm.Core.Network;
using Helm.Platform.Linux.Network;

namespace Helm.Platform.Linux.Tests.Network;

public sealed class SockDiagParserTests
{
    [Fact]
    public void Request_has_the_inet_diag_req_v2_layout()
    {
        var request = new byte[SockDiagParser.RequestDatagramLength];

        SockDiagParser.WriteRequest(request, 7, RawSocket.FamilyInet6, SockDiagParser.ProtocolTcp,
            SockDiagParser.TrafficStates, withTcpInfo: true);

        Assert.Equal(72, request.Length);
        Assert.Equal(72u, BinaryPrimitives.ReadUInt32LittleEndian(request));
        Assert.Equal(20, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4))); // SOCK_DIAG_BY_FAMILY
        Assert.Equal(0x301, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(6))); // NLM_F_REQUEST | NLM_F_DUMP
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(8)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12))); // nlmsg_pid
        Assert.Equal(10, request[16]); // AF_INET6
        Assert.Equal(6, request[17]); // IPPROTO_TCP
        Assert.Equal(2, request[18]); // 1 << (INET_DIAG_INFO - 1)
        Assert.Equal(0x0B36u, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(20)));
        Assert.All(request.AsSpan(24).ToArray(), b => Assert.Equal(0, b)); // inet_diag_sockid: any
    }

    [Fact]
    public void Dump_messages_give_endpoints_owner_inode_and_byte_counters()
    {
        var datagram = new DatagramBuilder()
            .Socket(5, RawSocket.FamilyInet, state: 1, [127, 0, 0, 1], 55036, [127, 0, 0, 1], 5555, uid: 1000,
                inode: 455734, tcpInfo: TcpInfo(received: 0, acked: 100001, sent: 100000, retrans: 0, length: 232))
            .Socket(5, RawSocket.FamilyInet6, state: 10, IPAddress.IPv6Loopback.GetAddressBytes(), 5556,
                new byte[16], 0, uid: 0, inode: 445862, tcpInfo: null)
            .Build();
        var sockets = new List<RawSocket>();

        Assert.Equal(DumpStatus.Continue,
            SockDiagParser.Parse(datagram, 5, TransportProtocol.Tcp, sockets, out _));

        Assert.Equal(2, sockets.Count);
        var client = sockets[0];
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 55036), client.LocalEndPoint());
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 5555), client.RemoteEndPoint());
        Assert.Equal(ConnectionState.Established, RawSocket.ToConnectionState(client.Protocol, client.State));
        Assert.Equal(1000u, client.UserId);
        Assert.Equal(455734UL, client.Inode);
        Assert.True(client.HasBytes);
        // bytes_sent - bytes_retrans, not bytes_acked (which counts the SYN).
        Assert.Equal(100000UL, client.BytesSent);
        Assert.Equal(0UL, client.BytesReceived);

        var listener = sockets[1];
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 5556), listener.LocalEndPoint());
        Assert.Null(listener.RemoteEndPoint());
        Assert.Equal(ConnectionState.Listen, RawSocket.ToConnectionState(listener.Protocol, listener.State));
        Assert.False(listener.HasBytes);
    }

    [Fact]
    public void Older_tcp_info_falls_back_to_bytes_acked_and_too_short_info_gives_no_counters()
    {
        var datagram = new DatagramBuilder()
            // 4.1 to 4.18: up to tcpi_bytes_received (136 bytes in 4.1, 192 in 4.18-ish): no bytes_sent yet.
            .Socket(1, RawSocket.FamilyInet, 1, [10, 0, 0, 2], 40000, [93, 184, 216, 34], 443, 0, 11,
                TcpInfo(received: 5000, acked: 301, sent: 0, retrans: 0, length: 192))
            // Before 4.1 (104 bytes): no counters at all; unknown, not 0.
            .Socket(1, RawSocket.FamilyInet, 1, [10, 0, 0, 2], 40001, [93, 184, 216, 34], 443, 0, 12,
                TcpInfo(received: 1, acked: 1, sent: 1, retrans: 0, length: 104))
            .Build();
        var sockets = new List<RawSocket>();

        SockDiagParser.Parse(datagram, 1, TransportProtocol.Tcp, sockets, out _);

        Assert.True(sockets[0].HasBytes);
        Assert.Equal(301UL, sockets[0].BytesSent);
        Assert.Equal(5000UL, sockets[0].BytesReceived);
        Assert.False(sockets[1].HasBytes);
    }

    [Fact]
    public void Retransmitted_bytes_are_not_counted_twice()
    {
        var datagram = new DatagramBuilder()
            .Socket(1, RawSocket.FamilyInet, 1, [10, 0, 0, 2], 40000, [1, 1, 1, 1], 443, 0, 11,
                TcpInfo(received: 0, acked: 0, sent: 1500, retrans: 500, length: 248))
            .Build();
        var sockets = new List<RawSocket>();

        SockDiagParser.Parse(datagram, 1, TransportProtocol.Tcp, sockets, out _);

        Assert.Equal(1000UL, sockets[0].BytesSent);
    }

    [Fact]
    public void Done_error_and_foreign_sequence_numbers()
    {
        var sockets = new List<RawSocket>();
        var stale = new DatagramBuilder()
            .Socket(4, RawSocket.FamilyInet, 1, [10, 0, 0, 2], 1, [10, 0, 0, 3], 2, 0, 1, null)
            .Done(4)
            .Build();

        // A leftover of dump 4 while waiting for dump 5: skipped entirely, including its DONE.
        Assert.Equal(DumpStatus.Continue, SockDiagParser.Parse(stale, 5, TransportProtocol.Tcp, sockets, out _));
        Assert.Empty(sockets);

        Assert.Equal(DumpStatus.Done,
            SockDiagParser.Parse(new DatagramBuilder().Done(5).Build(), 5, TransportProtocol.Tcp, sockets, out _));

        // udp_diag not loaded: NLMSG_ERROR with -ENOENT.
        Assert.Equal(DumpStatus.Failed, SockDiagParser.Parse(new DatagramBuilder().Error(5, -2).Build(), 5,
            TransportProtocol.Udp, sockets, out var errno));
        Assert.Equal(2, errno);

        // A dump interrupted by a changing table: DONE carries -EINTR... or any negative error.
        Assert.Equal(DumpStatus.Failed, SockDiagParser.Parse(new DatagramBuilder().Done(5, -4).Build(), 5,
            TransportProtocol.Tcp, sockets, out errno));
        Assert.Equal(4, errno);

        // An acknowledgement (error 0) is not a failure.
        Assert.Equal(DumpStatus.Continue, SockDiagParser.Parse(new DatagramBuilder().Error(5, 0).Build(), 5,
            TransportProtocol.Tcp, sockets, out _));
    }

    [Fact]
    public void Malformed_datagrams_fail_instead_of_reading_past_the_end()
    {
        var sockets = new List<RawSocket>();
        var datagram = new DatagramBuilder().Done(1).Build();
        BinaryPrimitives.WriteUInt32LittleEndian(datagram, 4000); // Claims more than there is.

        Assert.Equal(DumpStatus.Failed, SockDiagParser.Parse(datagram, 1, TransportProtocol.Tcp, sockets, out _));

        BinaryPrimitives.WriteUInt32LittleEndian(datagram, 8); // Shorter than a header.
        Assert.Equal(DumpStatus.Failed, SockDiagParser.Parse(datagram, 1, TransportProtocol.Tcp, sockets, out _));

        // A truncated inet_diag_msg is ignored; an attribute claiming too much ends the attribute walk.
        var shortMessage = new DatagramBuilder().Raw(1, SockDiagParser.SockDiagByFamily, new byte[40]).Build();
        Assert.Equal(DumpStatus.Continue,
            SockDiagParser.Parse(shortMessage, 1, TransportProtocol.Tcp, sockets, out _));
        Assert.Empty(sockets);

        var payload = new byte[SockDiagParser.MessageLength + 8];
        payload[0] = RawSocket.FamilyInet;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(SockDiagParser.MessageLength), 400);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(SockDiagParser.MessageLength + 2), 2);
        var badAttribute = new DatagramBuilder().Raw(1, SockDiagParser.SockDiagByFamily, payload).Build();
        Assert.Equal(DumpStatus.Continue,
            SockDiagParser.Parse(badAttribute, 1, TransportProtocol.Tcp, sockets, out _));
        Assert.False(Assert.Single(sockets).HasBytes);
    }

    [Fact]
    public void Ipv4_mapped_addresses_are_shown_as_ipv4()
    {
        var mapped = IPAddress.Parse("::ffff:192.168.1.20").GetAddressBytes();
        var datagram = new DatagramBuilder()
            .Socket(1, RawSocket.FamilyInet6, 1, mapped, 8080, IPAddress.Parse("::ffff:10.0.0.1").GetAddressBytes(),
                51000, 0, 3, null)
            .Build();
        var sockets = new List<RawSocket>();

        SockDiagParser.Parse(datagram, 1, TransportProtocol.Tcp, sockets, out _);

        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 8080), sockets[0].LocalEndPoint());
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 51000), sockets[0].RemoteEndPoint());
    }

    [Theory]
    [InlineData(1, ConnectionState.Established)]
    [InlineData(2, ConnectionState.SynSent)]
    [InlineData(3, ConnectionState.SynReceived)]
    [InlineData(4, ConnectionState.FinWait1)]
    [InlineData(5, ConnectionState.FinWait2)]
    [InlineData(6, ConnectionState.TimeWait)]
    [InlineData(7, ConnectionState.Closed)]
    [InlineData(8, ConnectionState.CloseWait)]
    [InlineData(9, ConnectionState.LastAck)]
    [InlineData(10, ConnectionState.Listen)]
    [InlineData(11, ConnectionState.Closing)]
    [InlineData(12, ConnectionState.SynReceived)]
    [InlineData(99, ConnectionState.Unknown)]
    public void Tcp_states_map_to_the_contract(byte state, ConnectionState expected)
    {
        Assert.Equal(expected, RawSocket.ToConnectionState(TransportProtocol.Tcp, state));
        Assert.Equal(ConnectionState.Bound, RawSocket.ToConnectionState(TransportProtocol.Udp, state));
    }

    [Fact]
    public void Parsing_a_dump_does_not_allocate_once_the_list_has_room()
    {
        var builder = new DatagramBuilder();
        for (var i = 0; i < 50; i++)
        {
            builder.Socket(3, RawSocket.FamilyInet, 1, [10, 0, 0, 2], (ushort)(40000 + i), [1, 1, 1, 1], 443, 0,
                (uint)(100 + i), TcpInfo(received: 1, acked: 2, sent: 2, retrans: 0, length: 232));
        }

        var datagram = builder.Build();
        var sockets = new List<RawSocket>(64);

        var allocated = Sources.Allocations.Measure(() =>
        {
            sockets.Clear();
            SockDiagParser.Parse(datagram, 3, TransportProtocol.Tcp, sockets, out _);
        });

        Assert.Equal(0, allocated);
        Assert.Equal(50, sockets.Count);
    }

    /// <summary>A <c>struct tcp_info</c> of the given length with the byte counters at their offsets.</summary>
    internal static byte[] TcpInfo(ulong received, ulong acked, ulong sent, ulong retrans, int length)
    {
        var info = new byte[length];
        if (length >= 136)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(120), acked);
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(128), received);
        }

        if (length >= 216)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(200), sent);
            BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(208), retrans);
        }

        return info;
    }

    /// <summary>Builds netlink datagrams as the kernel sends them (host order = little-endian).</summary>
    internal sealed class DatagramBuilder
    {
        private readonly List<byte> _bytes = [];

        public DatagramBuilder Socket(uint sequence, byte family, byte state, byte[] local, ushort localPort,
            byte[] remote, ushort remotePort, uint uid, uint inode, byte[]? tcpInfo)
        {
            var attributeLength = tcpInfo is null ? 0 : Align(4 + tcpInfo.Length);
            var payload = new byte[SockDiagParser.MessageLength + attributeLength];
            payload[0] = family;
            payload[1] = state;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), localPort);
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(6), remotePort);
            local.CopyTo(payload, 8);
            remote.CopyTo(payload, 24);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(64), uid);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(68), inode);
            if (tcpInfo is not null)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(72), (ushort)(4 + tcpInfo.Length));
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(74), SockDiagParser.InetDiagInfo);
                tcpInfo.CopyTo(payload, 76);
            }

            return Raw(sequence, SockDiagParser.SockDiagByFamily, payload);
        }

        public DatagramBuilder Done(uint sequence, int error = 0)
        {
            var payload = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(payload, error);
            return Raw(sequence, SockDiagParser.NlmsgDone, payload);
        }

        public DatagramBuilder Error(uint sequence, int error)
        {
            var payload = new byte[20];
            BinaryPrimitives.WriteInt32LittleEndian(payload, error);
            return Raw(sequence, SockDiagParser.NlmsgError, payload);
        }

        public DatagramBuilder Raw(uint sequence, ushort type, byte[] payload)
        {
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)(16 + payload.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), type);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 2); // NLM_F_MULTI
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), sequence);
            _bytes.AddRange(header);
            _bytes.AddRange(payload);
            while (_bytes.Count % 4 != 0)
            {
                _bytes.Add(0);
            }

            return this;
        }

        public byte[] Build() => [.. _bytes];

        private static int Align(int length) => (length + 3) & ~3;
    }
}
