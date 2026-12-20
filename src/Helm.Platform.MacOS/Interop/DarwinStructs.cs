using System.Runtime.InteropServices;

namespace Helm.Platform.MacOS.Interop;

// Mirrors of the Darwin structs HELM reads. Layouts follow apple-oss-distributions/xnu (main) and are pinned by
// tests (DarwinStructLayoutTests) against offsets worked out by hand from the headers cited on each struct.
// Both Apple ABIs (arm64, x86_64) are LP64 little-endian with natural alignment, which is also what
// LayoutKind.Sequential produces, so the same mirror serves both.
#pragma warning disable CA1815 // Native mirrors: value equality is never used.

/// <summary>
/// <c>struct vm_statistics64</c> (osfmk/mach/vm_statistics.h), rev2 layout: 160 bytes,
/// <c>__attribute__((aligned(8)))</c>. Rev1 kernels (before <c>swapped_count</c>) fill the first 152 bytes.
/// Page counts are in kernel pages (<c>host_page_size</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VmStatistics64
{
    public uint FreeCount;
    public uint ActiveCount;
    public uint InactiveCount;
    public uint WireCount;
    public ulong ZeroFillCount;
    public ulong Reactivations;
    public ulong Pageins;
    public ulong Pageouts;
    public ulong Faults;
    public ulong CowFaults;
    public ulong Lookups;
    public ulong Hits;
    public ulong Purges;
    public uint PurgeableCount;
    public uint SpeculativeCount;

    // Added in rev1.
    public ulong Decompressions;
    public ulong Compressions;
    public ulong Swapins;
    public ulong Swapouts;
    public uint CompressorPageCount;
    public uint ThrottledCount;
    public uint ExternalPageCount;
    public uint InternalPageCount;
    public ulong TotalUncompressedPagesInCompressor;

    // Added in rev2.
    public ulong SwappedCount;

    /// <summary><c>HOST_VM_INFO64_COUNT</c> (rev2): size in 32-bit integers.</summary>
    public const uint Rev2Count = 160 / sizeof(int);

    /// <summary>
    /// <c>HOST_VM_INFO64_REV1_COUNT</c> = <c>offsetof(swapped_count) / sizeof(integer_t)</c>. HELM needs at least
    /// rev1 for the compressor, internal and external page counts.
    /// </summary>
    public const uint Rev1Count = 152 / sizeof(int);
}

/// <summary>
/// <c>struct xsw_usage</c> (bsd/sys/sysctl.h), returned by <c>vm.swapusage</c>: 32 bytes.
/// <c>boolean_t</c> is a 32-bit int.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XswUsage
{
    public ulong Total;
    public ulong Available;
    public ulong Used;
    public uint PageSize;
    public int Encrypted;
}

/// <summary>
/// <c>struct timeval</c> (bsd/sys/_types/_timeval.h) on LP64: <c>__darwin_time_t</c> (long, 8 bytes) seconds and
/// <c>__darwin_suseconds_t</c> (int32) microseconds, padded to 16 bytes. Returned by <c>kern.boottime</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Timeval
{
    public long Seconds;
    public int Microseconds;
}

/// <summary><c>struct timeval32</c> (bsd/sys/_types/_timeval32.h): two int32, 8 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Timeval32
{
    public int Seconds;
    public int Microseconds;
}

/// <summary>
/// <c>struct if_data64</c> (bsd/net/if_var.h), declared inside <c>#pragma pack(4)</c>: 128 bytes, 4-byte aligned,
/// so the 64-bit counters may sit on 4-byte boundaries. On LP64 <c>IF_DATA_TIMEVAL</c> is <c>timeval32</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct IfData64
{
    public byte Type;
    public byte TypeLength;
    public byte Physical;
    public byte AddressLength;
    public byte HeaderLength;
    public byte ReceiveQuota;
    public byte TransmitQuota;
    public byte Unused1;
    public uint Mtu;
    public uint Metric;
    public ulong Baudrate;
    public ulong InputPackets;
    public ulong InputErrors;
    public ulong OutputPackets;
    public ulong OutputErrors;
    public ulong Collisions;
    public ulong InputBytes;
    public ulong OutputBytes;
    public ulong InputMulticasts;
    public ulong OutputMulticasts;
    public ulong InputQueueDrops;
    public ulong NoProtocol;
    public uint ReceiveTiming;
    public uint TransmitTiming;
    public Timeval32 LastChange;
}

/// <summary>
/// <c>struct if_msghdr2</c> (bsd/net/if.h): the <c>RTM_IFINFO2</c> message header of <c>NET_RT_IFLIST2</c>.
/// Natural alignment; <c>ifm_data</c> starts at 32 (its own alignment is 4 because of the pack(4) above).
/// 160 bytes. The interface's <c>sockaddr_dl</c> follows directly when <c>ifm_addrs</c> has <c>RTA_IFP</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct IfMsgHeader2
{
    public ushort MessageLength;
    public byte Version;
    public byte MessageType;
    public int Addresses;
    public int Flags;
    public ushort Index;
    public int SendQueueLength;
    public int SendQueueMaxLength;
    public int SendQueueDrops;
    public int Timer;
    public IfData64 Data;
}

/// <summary>
/// <c>struct ifmibdata</c> (bsd/net/if_mib.h), one per interface in <c>net.link.generic.ifalldata</c>: the name
/// (<c>IFNAMSIZ</c> = 16, NUL-terminated), five unsigned ints, four filler ints, then <c>if_data64</c> (4-byte
/// aligned) at 52. 180 bytes, no tail padding.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IfMibData
{
    /// <summary><c>IFNAMSIZ</c> (bsd/net/if.h).</summary>
    public const int NameSize = 16;

    public fixed byte Name[NameSize];
    public uint PromiscuousCount;
    public uint Flags;
    public uint SendQueueLength;
    public uint SendQueueMaxLength;
    public uint SendQueueDrops;
    public fixed uint Filler[4];
    public IfData64 Data;
}

/// <summary>
/// <c>struct sockaddr_dl</c> (bsd/net/if_dl.h) fixed part: 8 bytes, then <c>sdl_data</c> holding
/// <c>sdl_nlen</c> name bytes (no NUL) followed by the link-level address.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SockaddrDlHeader
{
    public byte Length;
    public byte Family;
    public ushort Index;
    public byte Type;
    public byte NameLength;
    public byte AddressLength;
    public byte SelectorLength;
}

#pragma warning restore CA1815

/// <summary>
/// Constants of the routing messages and the interface MIB (bsd/net/route.h, bsd/net/if_mib.h, bsd/sys/socket.h,
/// bsd/sys/sysctl.h).
/// </summary>
internal static class RouteConstants
{
    /// <summary><c>CTL_NET</c> (bsd/sys/sysctl.h).</summary>
    public const int CtlNet = 4;

    /// <summary><c>PF_ROUTE</c> = <c>AF_ROUTE</c> (bsd/sys/socket.h).</summary>
    public const int PfRoute = 17;

    /// <summary><c>NET_RT_IFLIST2</c> (bsd/sys/socket.h).</summary>
    public const int NetRtIfList2 = 6;

    /// <summary><c>RTM_IFINFO2</c> (bsd/net/route.h).</summary>
    public const byte RtmIfInfo2 = 0x12;

    /// <summary><c>RTA_IFP</c> (bsd/net/route.h): the interface's link sockaddr is present.</summary>
    public const int RtaIfp = 0x10;

    /// <summary><c>AF_LINK</c> (bsd/sys/socket.h).</summary>
    public const byte AfLink = 18;

    /// <summary><c>PF_LINK</c> = <c>AF_LINK</c> (bsd/sys/socket.h): the <c>net.link</c> sysctl node.</summary>
    public const int PfLink = AfLink;

    /// <summary><c>NETLINK_GENERIC</c> (bsd/net/if_mib.h): <c>net.link.generic</c>.</summary>
    public const int NetLinkGeneric = 0;

    /// <summary><c>IFMIB_IFALLDATA</c> (bsd/net/if_mib.h): all interfaces at once.</summary>
    public const int IfMibIfAllData = 3;

    /// <summary><c>IFDATA_GENERAL</c> (bsd/net/if_mib.h): <c>struct ifmibdata</c>.</summary>
    public const int IfDataGeneral = 1;
}
