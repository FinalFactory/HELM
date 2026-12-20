using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Helm.Core.Network;

namespace Helm.Platform.Linux.Network;

/// <summary>Outcome of parsing one netlink datagram of a sock_diag dump.</summary>
internal enum DumpStatus : byte
{
    /// <summary>More datagrams follow.</summary>
    Continue,

    /// <summary><c>NLMSG_DONE</c>: the dump is complete.</summary>
    Done,

    /// <summary><c>NLMSG_ERROR</c> with an error, or a malformed datagram.</summary>
    Failed,
}

/// <summary>
/// Builds <c>SOCK_DIAG_BY_FAMILY</c> requests and parses the replies (include/uapi/linux/inet_diag.h,
/// linux/netlink.h, linux/tcp.h). Pure functions over bytes, so they are tested on any OS. Netlink headers and
/// <c>inet_diag_msg</c> integers are in host byte order (little-endian on every platform HELM ships: x86_64,
/// arm64); ports and addresses are in network order.
/// </summary>
internal static class SockDiagParser
{
    /// <summary><c>struct nlmsghdr</c>: len, type, flags, seq, pid.</summary>
    public const int HeaderLength = 16;

    /// <summary>
    /// <c>struct inet_diag_req_v2</c>: family, protocol, ext, pad, states, then <c>inet_diag_sockid</c> (48).
    /// </summary>
    public const int RequestLength = 56;

    /// <summary>
    /// <c>struct inet_diag_msg</c>: family, state, timer, retrans, sockid (48), expires, rqueue, wqueue, uid, inode.
    /// </summary>
    public const int MessageLength = 72;

    public const ushort SockDiagByFamily = 20;
    public const ushort NlmsgError = 2;
    public const ushort NlmsgDone = 3;
    public const ushort FlagRequest = 0x1;
    public const ushort FlagDump = 0x300; // NLM_F_ROOT | NLM_F_MATCH

    /// <summary><c>INET_DIAG_INFO</c>: the attribute carrying <c>struct tcp_info</c>.</summary>
    public const ushort InetDiagInfo = 2;

    public const byte ProtocolTcp = 6;
    public const byte ProtocolUdp = 17;

    /// <summary>Every state (bit n = state n).</summary>
    public const uint AllStates = 0xFFFFFFFF;

    /// <summary>
    /// States whose sockets move data and carry tcp_info: established, syn-sent, fin-wait 1/2, close-wait,
    /// last-ack, closing. Listening, time-wait and request sockets are left out of the traffic dump.
    /// </summary>
    public const uint TrafficStates = (1u << 1) | (1u << 2) | (1u << 4) | (1u << 5) | (1u << 8) | (1u << 9) |
        (1u << 11);

    /// <summary>
    /// <c>offsetof(struct tcp_info, tcpi_bytes_acked)</c> (linux/tcp.h, since 4.1; stable since fields are only
    /// appended). <c>tcpi_bytes_received</c> follows at 128.
    /// </summary>
    public const int TcpInfoBytesAckedOffset = 120;

    public const int TcpInfoBytesReceivedOffset = 128;

    /// <summary>
    /// <c>tcpi_bytes_sent</c> (payload sent, retransmissions included) and <c>tcpi_bytes_retrans</c>, since 4.19.
    /// Preferred for "sent": <c>tcpi_bytes_acked</c> also counts the SYN of an active open (100001 after sending
    /// 100000 bytes, measured on 6.18).
    /// </summary>
    public const int TcpInfoBytesSentOffset = 200;

    public const int TcpInfoBytesRetransOffset = 208;

    /// <summary>Request plus header: 72 bytes.</summary>
    public const int RequestDatagramLength = HeaderLength + RequestLength;

    /// <summary>
    /// Writes one dump request into <paramref name="destination"/> (at least <see cref="RequestDatagramLength"/>
    /// bytes): all sockets of a family and protocol in <paramref name="states"/>, with tcp_info when
    /// <paramref name="withTcpInfo"/>.
    /// </summary>
    public static void WriteRequest(Span<byte> destination, uint sequence, byte family, byte protocol, uint states,
        bool withTcpInfo)
    {
        var request = destination[..RequestDatagramLength];
        request.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(request, RequestDatagramLength);
        BinaryPrimitives.WriteUInt16LittleEndian(request[4..], SockDiagByFamily);
        BinaryPrimitives.WriteUInt16LittleEndian(request[6..], FlagRequest | FlagDump);
        BinaryPrimitives.WriteUInt32LittleEndian(request[8..], sequence);
        request[HeaderLength] = family;
        request[HeaderLength + 1] = protocol;
        request[HeaderLength + 2] = withTcpInfo ? (byte)(1 << (InetDiagInfo - 1)) : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(request[(HeaderLength + 4)..], states);
    }

    /// <summary>
    /// Appends the sockets of one datagram to <paramref name="sockets"/>. Messages with another sequence number
    /// (left over from an earlier, interrupted dump) are skipped.
    /// </summary>
    /// <param name="errno">The kernel's error for <see cref="DumpStatus.Failed"/>, 0 for a malformed datagram.</param>
    public static DumpStatus Parse(ReadOnlySpan<byte> datagram, uint sequence, TransportProtocol protocol,
        List<RawSocket> sockets, out int errno)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        errno = 0;
        var offset = 0;
        while (datagram.Length - offset >= HeaderLength)
        {
            var header = datagram[offset..];
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length < HeaderLength || length > (uint)header.Length)
            {
                return DumpStatus.Failed;
            }

            var message = header[..(int)length];
            var type = BinaryPrimitives.ReadUInt16LittleEndian(message[4..]);
            var messageSequence = BinaryPrimitives.ReadUInt32LittleEndian(message[8..]);
            var payload = message[HeaderLength..];
            offset += Align(length);
            if (messageSequence != sequence)
            {
                continue;
            }

            switch (type)
            {
                case NlmsgDone:
                    // The payload is an int: 0, or a negative error when the dump failed midway.
                    if (payload.Length >= 4 && BinaryPrimitives.ReadInt32LittleEndian(payload) is < 0 and var done)
                    {
                        errno = -done;
                        return DumpStatus.Failed;
                    }

                    return DumpStatus.Done;
                case NlmsgError:
                    var error = payload.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(payload) : 0;
                    if (error != 0)
                    {
                        errno = -error;
                        return DumpStatus.Failed;
                    }

                    continue; // An acknowledgement.
                case SockDiagByFamily:
                    if (payload.Length >= MessageLength)
                    {
                        sockets.Add(ParseMessage(payload, protocol));
                    }

                    continue;
                default:
                    continue;
            }
        }

        return DumpStatus.Continue;
    }

    /// <summary>One <c>inet_diag_msg</c> and its attributes.</summary>
    internal static RawSocket ParseMessage(ReadOnlySpan<byte> payload, TransportProtocol protocol)
    {
        var socket = new RawSocket
        {
            Protocol = protocol,
            Family = payload[0],
            State = payload[1],
            LocalPort = BinaryPrimitives.ReadUInt16BigEndian(payload[4..]),
            RemotePort = BinaryPrimitives.ReadUInt16BigEndian(payload[6..]),
            UserId = BinaryPrimitives.ReadUInt32LittleEndian(payload[64..]),
            Inode = BinaryPrimitives.ReadUInt32LittleEndian(payload[68..]),
        };
        var addressLength = socket.Family == RawSocket.FamilyInet ? 4 : 16;
        payload.Slice(8, addressLength).CopyTo(socket.LocalAddress);
        payload.Slice(24, addressLength).CopyTo(socket.RemoteAddress);

        // Attributes: struct rtattr { u16 len; u16 type; } + payload, each aligned to 4.
        var attributes = payload[MessageLength..];
        while (attributes.Length >= 4)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(attributes);
            var type = BinaryPrimitives.ReadUInt16LittleEndian(attributes[2..]);
            if (length < 4 || length > attributes.Length)
            {
                break;
            }

            if (type == InetDiagInfo)
            {
                // Older kernels send a shorter tcp_info (the size grew over time): length-checked, never guessed.
                var info = attributes[4..length];
                if (info.Length >= TcpInfoBytesReceivedOffset + 8)
                {
                    socket.HasBytes = true;
                    socket.BytesReceived =
                        BinaryPrimitives.ReadUInt64LittleEndian(info[TcpInfoBytesReceivedOffset..]);
                    if (info.Length >= TcpInfoBytesRetransOffset + 8)
                    {
                        var sent = BinaryPrimitives.ReadUInt64LittleEndian(info[TcpInfoBytesSentOffset..]);
                        var retransmitted = BinaryPrimitives.ReadUInt64LittleEndian(info[TcpInfoBytesRetransOffset..]);
                        socket.BytesSent = sent >= retransmitted ? sent - retransmitted : 0;
                    }
                    else
                    {
                        // 4.1 to 4.18: acknowledged bytes, one more than the payload on actively opened sockets.
                        var acked = BinaryPrimitives.ReadUInt64LittleEndian(info[TcpInfoBytesAckedOffset..]);
                        socket.BytesSent = acked;
                    }
                }
            }

            var next = Align(length);
            if (next >= attributes.Length)
            {
                break;
            }

            attributes = attributes[next..];
        }

        return socket;
    }

    private static int Align(uint length) => (int)((length + 3) & ~3u);
}

/// <summary>
/// Parses <c>/proc/net/{tcp,tcp6,udp,udp6}</c> (net/ipv4/tcp_ipv4.c <c>get_tcp4_sock</c>, net/ipv6/tcp_ipv6.c): the
/// fallback when netlink sock_diag is not available. No byte counters. Addresses are the in-memory 32-bit words
/// printed with <c>%08X</c>, so on a little-endian machine "0100007F" is 127.0.0.1.
/// </summary>
internal static class ProcNetParser
{
    public static void Parse(ReadOnlySpan<byte> content, TransportProtocol protocol, byte family,
        List<RawSocket> sockets)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        var lines = new IO.LineReader(content);
        _ = lines.TryReadLine(out _); // Header.
        while (lines.TryReadLine(out var line))
        {
            if (TryParseLine(line, protocol, family, out var socket))
            {
                sockets.Add(socket);
            }
        }
    }

    internal static bool TryParseLine(ReadOnlySpan<byte> line, TransportProtocol protocol, byte family,
        out RawSocket socket)
    {
        socket = new RawSocket { Protocol = protocol, Family = family };
        // "  0: 0100007F:15B3 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 447523 …"
        var tokens = new IO.TokenReader(line);
        if (!tokens.TryNext(out var slot) || slot.IsEmpty || slot[^1] != (byte)':' ||
            !tokens.TryNext(out var local) || !TryParseEndPoint(local, family, ref socket.LocalAddress,
                out socket.LocalPort) ||
            !tokens.TryNext(out var remote) || !TryParseEndPoint(remote, family, ref socket.RemoteAddress,
                out socket.RemotePort) ||
            !tokens.TryNext(out var state) || !TryParseHex(state, out var stateValue) || stateValue > 0xFF ||
            !tokens.Skip(3) || // tx_queue:rx_queue, tr:tm->when, retrnsmt
            !tokens.TryNextUInt64(out var uid) || uid > uint.MaxValue ||
            !tokens.Skip(1) || // timeout
            !tokens.TryNextUInt64(out var inode))
        {
            return false;
        }

        socket.State = (byte)stateValue;
        socket.UserId = (uint)uid;
        socket.Inode = inode;
        return true;
    }

    private static bool TryParseEndPoint(ReadOnlySpan<byte> text, byte family, ref AddressBytes address,
        out ushort port)
    {
        port = 0;
        var colon = text.IndexOf((byte)':');
        var words = family == RawSocket.FamilyInet ? 1 : 4;
        if (colon != words * 8 || !TryParseHex(text[(colon + 1)..], out var portValue) || portValue > ushort.MaxValue)
        {
            return false;
        }

        Span<byte> bytes = address;
        for (var i = 0; i < words; i++)
        {
            if (!TryParseHex(text.Slice(i * 8, 8), out var word))
            {
                return false;
            }

            // The kernel printed the word as a host integer; its memory bytes are the address bytes.
            MemoryMarshal.Write(bytes[(i * 4)..], (uint)word);
        }

        port = (ushort)portValue;
        return true;
    }

    private static bool TryParseHex(ReadOnlySpan<byte> text, out ulong value) =>
        System.Buffers.Text.Utf8Parser.TryParse(text, out value, out var consumed, 'X') && consumed == text.Length &&
        !text.IsEmpty;
}
