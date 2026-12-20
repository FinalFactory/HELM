using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using Helm.Core.Network;

namespace Helm.Platform.MacOS.Network;

// Mirrors of the libproc socket structs, from apple-oss-distributions/xnu (main) bsd/sys/proc_info.h. Declared
// sequentially with natural alignment (LP64, both Apple ABIs), so the runtime computes the offsets independently of
// the numbers worked out by hand in the comments; SocketStructLayoutTests pins both (socket_fdinfo is 792 bytes, as
// in gopsutil's sizeof for darwin).
#pragma warning disable CA1815 // Native mirrors: value equality is never used.

/// <summary><c>struct proc_fdinfo</c>: one entry of <c>PROC_PIDLISTFDS</c> (8 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProcFdInfo
{
    /// <summary><c>PROX_FDTYPE_SOCKET</c>.</summary>
    public const uint TypeSocket = 2;

    public int Descriptor;
    public uint Type;
}

/// <summary><c>struct proc_fileinfo</c> (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProcFileInfo
{
    public uint OpenFlags;
    public uint Status;
    public long Offset;
    public int Type;
    public uint GuardFlags;
}

/// <summary><c>struct vinfo_stat</c> (136 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VinfoStat
{
    public uint Device;
    public ushort Mode;
    public ushort LinkCount;
    public ulong Inode;
    public uint Uid;
    public uint Gid;
    public long AccessTime;
    public long AccessTimeNanoseconds;
    public long ModificationTime;
    public long ModificationTimeNanoseconds;
    public long ChangeTime;
    public long ChangeTimeNanoseconds;
    public long BirthTime;
    public long BirthTimeNanoseconds;
    public long Size;
    public long Blocks;
    public int BlockSize;
    public uint Flags;
    public uint Generation;
    public uint RawDevice;
    public long Spare0;
    public long Spare1;
}

/// <summary><c>struct sockbuf_info</c> (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SockbufInfo
{
    public uint ByteCount;
    public uint HighWater;
    public uint MbufCount;
    public uint MbufMax;
    public uint LowWater;
    public short Flags;
    public short Timeout;
}

/// <summary>
/// The address unions of <c>in_sockinfo</c> (<c>struct in4in6_addr</c> / <c>struct in6_addr</c>): 16 bytes, aligned
/// to 4. IPv4 is in the last four bytes (<c>i46a_addr4</c> after three padding words).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct In4In6Address
{
    public uint Word0;
    public uint Word1;
    public uint Word2;
    public uint Word3;
}

/// <summary>The <c>insi_v4</c> part: <c>u_char in4_tos</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InSockInfoV4
{
    public byte TypeOfService;
}

/// <summary>The <c>insi_v6</c> part (12 bytes, aligned to 4).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InSockInfoV6
{
    public byte HopLimit;
    public int Checksum;
    public ushort InterfaceIndex;
    public short Hops;
}

/// <summary>
/// <c>struct in_sockinfo</c> (80 bytes): fport 0, lport 4 (ports in network order in an int), gencnt 8, flags 16,
/// flow 20, vflag 24, ip_ttl 25, rfu_1 28, faddr 32, laddr 48, v4 64, v6 68.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InSockInfo
{
    /// <summary><c>INI_IPV4</c> and <c>INI_IPV6</c> bits of <see cref="VersionFlags"/>.</summary>
    public const byte IpV4 = 0x1;

    public const byte IpV6 = 0x2;

    public int ForeignPort;
    public int LocalPort;
    public ulong GenerationCount;
    public uint Flags;
    public uint Flow;
    public byte VersionFlags;
    public byte IpTtl;
    public uint Reserved;
    public In4In6Address ForeignAddress;
    public In4In6Address LocalAddress;
    public InSockInfoV4 V4;
    public InSockInfoV6 V6;
}

/// <summary><c>struct tcp_sockinfo</c> (120 bytes): in_sockinfo, then the TCP state at 80.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TcpSockInfo
{
    public InSockInfo Internet;

    /// <summary><c>tcpsi_state</c>: <c>TSI_S_CLOSED</c> 0 … <c>TSI_S_TIME_WAIT</c> 10.</summary>
    public int State;

    public fixed int Timers[4];
    public int MaximumSegmentSize;
    public uint Flags;
    public uint Reserved;
    public ulong ControlBlock;
}

/// <summary>
/// The <c>soi_proto</c> union (528 bytes, aligned to 8): its largest member is <c>un_sockinfo</c> (two 64-bit handles
/// and two 255-byte address buffers = 526, padded).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SocketInfoProtocol
{
    public fixed ulong Storage[66];
}

/// <summary>
/// <c>struct socket_info</c> (768 bytes): vinfo_stat, so 136, pcb 144, type 152, protocol 156, family 160, shorts
/// 164 to 179, oobmark 180, rcv 184, snd 208, kind 232, rfu_1 236, proto 240.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SocketInfo
{
    /// <summary><c>SOCKINFO_IN</c> and <c>SOCKINFO_TCP</c> values of <see cref="Kind"/>.</summary>
    public const int KindInternet = 1;

    public const int KindTcp = 2;

    public VinfoStat Stat;
    public ulong Socket;
    public ulong ControlBlock;
    public int Type;
    public int Protocol;
    public int Family;
    public short Options;
    public short Linger;
    public short State;
    public short QueueLength;
    public short IncompleteQueueLength;
    public short QueueLimit;
    public short Timeout;
    public ushort Error;
    public uint OutOfBandMark;
    public SockbufInfo Receive;
    public SockbufInfo Send;
    public int Kind;
    public uint Reserved;
    public SocketInfoProtocol ProtocolInfo;
}

/// <summary><c>struct socket_fdinfo</c> (792 bytes): what <c>proc_pidfdinfo(PROC_PIDFDSOCKETINFO)</c> fills.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SocketFdInfo
{
    public ProcFileInfo File;
    public SocketInfo Socket;
}

#pragma warning restore CA1815

/// <summary>
/// Turns a <see cref="SocketFdInfo"/> into a <see cref="NetworkConnection"/>. Pure, tested on any OS.
/// </summary>
internal static class MacSocketParser
{
    public const int AfInet = 2;
    public const int AfInet6 = 30;
    public const int ProtocolTcp = 6;
    public const int ProtocolUdp = 17;

    /// <returns>False for anything but a TCP or UDP socket over IPv4/IPv6.</returns>
    public static unsafe bool TryParse(in SocketFdInfo info, int processId, out NetworkConnection? connection)
    {
        connection = null;
        ref readonly var socket = ref info.Socket;
        if (socket.Family is not (AfInet or AfInet6) || socket.Protocol is not (ProtocolTcp or ProtocolUdp) ||
            socket.Kind is not (SocketInfo.KindInternet or SocketInfo.KindTcp))
        {
            return false;
        }

        var protocolBytes = MemoryMarshal.AsBytes(new ReadOnlySpan<SocketInfoProtocol>(in socket.ProtocolInfo));
        var internet = MemoryMarshal.Read<InSockInfo>(protocolBytes);
        var isTcp = socket.Protocol == ProtocolTcp;
        var state = ConnectionState.Bound;
        if (isTcp)
        {
            state = socket.Kind == SocketInfo.KindTcp
                ? ToConnectionState(MemoryMarshal.Read<TcpSockInfo>(protocolBytes).State)
                : ConnectionState.Unknown;
        }

        var isV4 = (internet.VersionFlags & InSockInfo.IpV4) != 0;
        var local = new IPEndPoint(Address(internet.LocalAddress, isV4), Port(internet.LocalPort));
        var remoteAddress = Address(internet.ForeignAddress, isV4);
        var remotePort = Port(internet.ForeignPort);
        var remote = remotePort == 0 && (remoteAddress.Equals(IPAddress.Any) || remoteAddress.Equals(IPAddress.IPv6Any))
            ? null
            : new IPEndPoint(remoteAddress, remotePort);
        connection = new NetworkConnection(isTcp ? TransportProtocol.Tcp : TransportProtocol.Udp, local, remote,
            state, processId);
        return true;
    }

    /// <summary><c>TSI_S_*</c> (bsd/sys/proc_info.h) in the contract's terms.</summary>
    public static ConnectionState ToConnectionState(int state) => state switch
    {
        0 => ConnectionState.Closed,
        1 => ConnectionState.Listen,
        2 => ConnectionState.SynSent,
        3 => ConnectionState.SynReceived,
        4 => ConnectionState.Established,
        5 => ConnectionState.CloseWait,
        6 => ConnectionState.FinWait1,
        7 => ConnectionState.Closing,
        8 => ConnectionState.LastAck,
        9 => ConnectionState.FinWait2,
        10 => ConnectionState.TimeWait,
        _ => ConnectionState.Unknown,
    };

    /// <summary>Ports are stored in network order in an int (lsof: <c>ntohs((u_short)insi_lport)</c>).</summary>
    private static int Port(int stored) => BinaryPrimitives.ReverseEndianness((ushort)stored);

    private static IPAddress Address(in In4In6Address address, bool isV4)
    {
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<In4In6Address>(in address));
        if (isV4)
        {
            return new IPAddress(bytes[12..16]);
        }

        var v6 = new IPAddress(bytes);
        return v6.IsIPv4MappedToIPv6 ? v6.MapToIPv4() : v6;
    }
}
