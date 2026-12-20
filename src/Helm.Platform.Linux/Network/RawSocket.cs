using System.Net;
using System.Runtime.CompilerServices;
using Helm.Core.Network;

namespace Helm.Platform.Linux.Network;

/// <summary>Sixteen address bytes in network order (IPv4 uses the first four).</summary>
[InlineArray(16)]
internal struct AddressBytes
{
    private byte _element;
}

/// <summary>
/// One socket as the kernel lists it (sock_diag or <c>/proc/net/*</c>), before its owner is known. A value type so
/// the per-tick dump fills a reused list without allocating.
/// </summary>
internal struct RawSocket
{
    public TransportProtocol Protocol;

    /// <summary><c>AF_INET</c> (2) or <c>AF_INET6</c> (10).</summary>
    public byte Family;

    /// <summary>Kernel socket state (include/net/tcp_states.h): 1 established … 10 listen, 12 new-syn-recv.</summary>
    public byte State;

    public AddressBytes LocalAddress;
    public ushort LocalPort;
    public AddressBytes RemoteAddress;
    public ushort RemotePort;

    /// <summary>Owning user id of the socket.</summary>
    public uint UserId;

    /// <summary>Socket inode (matches <c>socket:[inode]</c> in <c>/proc/&lt;pid&gt;/fd</c>); 0 for time-wait.</summary>
    public ulong Inode;

    /// <summary>tcp_info was present and long enough for the byte counters (kernel 4.1+).</summary>
    public bool HasBytes;

    /// <summary>
    /// Payload bytes sent once (<c>tcpi_bytes_sent - tcpi_bytes_retrans</c>; before 4.19 <c>tcpi_bytes_acked</c>).
    /// </summary>
    public ulong BytesSent;

    /// <summary><c>tcpi_bytes_received</c>: payload bytes received.</summary>
    public ulong BytesReceived;

    public const byte FamilyInet = 2;
    public const byte FamilyInet6 = 10;

    /// <summary>The kernel's TCP states (include/net/tcp_states.h), in the contract's terms.</summary>
    public static ConnectionState ToConnectionState(TransportProtocol protocol, byte state) =>
        protocol == TransportProtocol.Udp ? ConnectionState.Bound : state switch
        {
            1 => ConnectionState.Established,
            2 => ConnectionState.SynSent,
            3 or 12 => ConnectionState.SynReceived, // 12: TCP_NEW_SYN_RECV (request socket).
            4 => ConnectionState.FinWait1,
            5 => ConnectionState.FinWait2,
            6 => ConnectionState.TimeWait,
            7 => ConnectionState.Closed,
            8 => ConnectionState.CloseWait,
            9 => ConnectionState.LastAck,
            10 => ConnectionState.Listen,
            11 => ConnectionState.Closing,
            _ => ConnectionState.Unknown,
        };

    public readonly IPEndPoint LocalEndPoint() => new(Address(LocalAddress), LocalPort);

    /// <summary>
    /// The peer, or null for a listening TCP or an unconnected UDP socket (all-zero address and port).
    /// </summary>
    public readonly IPEndPoint? RemoteEndPoint()
    {
        ReadOnlySpan<byte> bytes = RemoteAddress;
        if (RemotePort == 0 && !bytes[..AddressLength].ContainsAnyExcept((byte)0))
        {
            return null;
        }

        return new IPEndPoint(Address(RemoteAddress), RemotePort);
    }

    private readonly int AddressLength => Family == FamilyInet ? 4 : 16;

    /// <summary>IPv4-mapped IPv6 addresses (dual-stack sockets talking IPv4) are shown as IPv4.</summary>
    private readonly IPAddress Address(in AddressBytes bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        var address = new IPAddress(span[..AddressLength]);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }
}
