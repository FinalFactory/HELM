using System.Buffers.Binary;
using Helm.Core.Network;

namespace Helm.Platform.Windows.Network;

/// <summary>
/// Parses the send/receive events of the <c>Microsoft-Windows-Kernel-Network</c> ETW provider. Pure functions, so
/// they are tested with synthetic payloads on any OS.
/// </summary>
/// <remarks>
/// Event ids and payload layout from the provider manifest on Windows 11 26200 (<c>wevtutil gp
/// Microsoft-Windows-Kernel-Network /ge /gm</c> for ids and keywords, <c>(Get-WinEvent -ListProvider
/// Microsoft-Windows-Kernel-Network).Events</c> for the templates), all version 0:
/// <list type="table">
/// <item><term>10 / 11</term><description>TCPv4 sent / received (keyword 0x10)</description></item>
/// <item><term>26 / 27</term><description>TCPv6 sent / received (keyword 0x20)</description></item>
/// <item><term>42 / 43</term><description>UDPv4 sent / received (keyword 0x10)</description></item>
/// <item><term>58 / 59</term><description>UDPv6 sent / received (keyword 0x20)</description></item>
/// </list>
/// Every one of these templates starts with <c>PID</c> (UInt32, the process that owns the socket, not the thread
/// context the event was raised in) and <c>size</c> (UInt32, payload bytes), followed by daddr, saddr (UInt32 for
/// IPv4, 16 bytes for IPv6), dport, sport (UInt16) and, for TCP sends, startime/endtime, then seqnum and connid
/// (UInt32). Retransmits (14/30) and "copied in protocol" events (18/34) are not counted: the bytes were already
/// counted when first sent, or are not network traffic.
/// </remarks>
internal static class KernelNetworkEvents
{
    /// <summary>{7DD42A49-5329-4832-8DFD-43D979153A88}.</summary>
    public static readonly Guid ProviderId = new(0x7DD42A49, 0x5329, 0x4832, 0x8D, 0xFD, 0x43, 0xD9, 0x79, 0x15, 0x3A, 0x88);

    /// <summary>KERNEL_NETWORK_KEYWORD_IPV4 | KERNEL_NETWORK_KEYWORD_IPV6.</summary>
    public const ulong Keywords = 0x10 | 0x20;

    private const int Ipv4Address = 4;
    private const int Ipv6Address = 16;

    /// <summary>Reads the owning process and byte count of a send or receive event.</summary>
    /// <returns>False for other events and for payloads shorter than their manifest template.</returns>
    public static bool TryParse(ushort eventId, ReadOnlySpan<byte> payload, out int processId, out uint bytes,
        out TrafficDirection direction, out TransportProtocol protocol)
    {
        processId = 0;
        bytes = 0;
        (direction, protocol, var addressBytes, var tcpSend) = eventId switch
        {
            10 => (TrafficDirection.Send, TransportProtocol.Tcp, Ipv4Address, true),
            11 => (TrafficDirection.Receive, TransportProtocol.Tcp, Ipv4Address, false),
            26 => (TrafficDirection.Send, TransportProtocol.Tcp, Ipv6Address, true),
            27 => (TrafficDirection.Receive, TransportProtocol.Tcp, Ipv6Address, false),
            42 => (TrafficDirection.Send, TransportProtocol.Udp, Ipv4Address, false),
            43 => (TrafficDirection.Receive, TransportProtocol.Udp, Ipv4Address, false),
            58 => (TrafficDirection.Send, TransportProtocol.Udp, Ipv6Address, false),
            59 => (TrafficDirection.Receive, TransportProtocol.Udp, Ipv6Address, false),
            _ => (default(TrafficDirection), default(TransportProtocol), 0, false),
        };

        if (addressBytes == 0 || payload.Length < MinimumLength(addressBytes, tcpSend))
        {
            return false;
        }

        var pid = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (pid > int.MaxValue)
        {
            return false;
        }

        processId = (int)pid;
        bytes = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
        return true;
    }

    /// <summary>PID, size, two addresses, two ports, [startime, endtime,] seqnum, connid.</summary>
    internal static int MinimumLength(int addressBytes, bool tcpSend) =>
        4 + 4 + (2 * addressBytes) + 2 + 2 + (tcpSend ? 8 : 0) + 4 + 4;
}
