using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// IP Helper: sockets with their owning process, and per-connection TCP statistics. Layouts were checked with MSVC
// against tcpmib.h, udpmib.h and tcpestats.h of SDK 10.0.26100 (tests/…/Network/ConnectionTableTests.cs pins them).
internal static partial class NativeMethods
{
    public const uint AfInet = 2;
    public const uint AfInet6 = 23;

    /// <summary>TCP_TABLE_CLASS TCP_TABLE_OWNER_PID_ALL: MIB_TCPTABLE_OWNER_PID / MIB_TCP6TABLE_OWNER_PID.</summary>
    public const int TcpTableOwnerPidAll = 5;

    /// <summary>UDP_TABLE_CLASS UDP_TABLE_OWNER_PID: MIB_UDPTABLE_OWNER_PID / MIB_UDP6TABLE_OWNER_PID.</summary>
    public const int UdpTableOwnerPid = 1;

    /// <summary>Row sizes and offsets (bytes). Tables start with a DWORD count; rows follow at offset 4.</summary>
    public const int TableRowsOffset = 4;

    public const int Tcp4RowSize = 24;  // state, local addr, local port, remote addr, remote port, pid
    public const int Tcp6RowSize = 56;  // local addr[16], scope, port, remote addr[16], scope, port, state, pid
    public const int Udp4RowSize = 12;  // local addr, local port, pid
    public const int Udp6RowSize = 28;  // local addr[16], scope, port, pid

    /// <summary>TCP_ESTATS_TYPE TcpConnectionEstatsData.</summary>
    public const int TcpConnectionEstatsData = 1;

    public const uint ErrorSuccess = 0;

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetExtendedTcpTable(void* table, uint* size, int order, uint addressFamily,
        int tableClass, uint reserved);

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetExtendedUdpTable(void* table, uint* size, int order, uint addressFamily,
        int tableClass, uint reserved);

    /// <summary>Row is a MIB_TCPROW (20 bytes: the first five DWORDs of MIB_TCPROW_OWNER_PID).</summary>
    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetPerTcpConnectionEStats(void* row, int statsType, byte* rw, uint rwVersion,
        uint rwSize, byte* ros, uint rosVersion, uint rosSize, byte* rod, uint rodVersion, uint rodSize);

    /// <summary>Needs administrator rights.</summary>
    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint SetPerTcpConnectionEStats(void* row, int statsType, byte* rw, uint rwVersion,
        uint rwSize, uint offset);

    /// <summary>Row is a MIB_TCP6ROW (52 bytes: State first, unlike MIB_TCP6ROW_OWNER_PID).</summary>
    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetPerTcp6ConnectionEStats(void* row, int statsType, byte* rw, uint rwVersion,
        uint rwSize, byte* ros, uint rosVersion, uint rosSize, byte* rod, uint rodVersion, uint rodSize);

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint SetPerTcp6ConnectionEStats(void* row, int statsType, byte* rw, uint rwVersion,
        uint rwSize, uint offset);

    /// <summary>TCP_ESTATS_DATA_ROD_v0 (96 bytes); only the byte counters are used.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TcpEstatsDataRod
    {
        public ulong DataBytesOut;
        public ulong DataSegsOut;
        public ulong DataBytesIn;
        public ulong DataSegsIn;
        public ulong SegsOut;
        public ulong SegsIn;
        public uint SoftErrors;
        public uint SoftErrorReason;
        public uint SndUna;
        public uint SndNxt;
        public uint SndMax;
        public ulong ThruBytesAcked;
        public uint RcvNxt;
        public ulong ThruBytesReceived;
    }

    /// <summary>MIB_TCP6ROW (52 bytes), the key of the IPv6 EStats calls.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct MibTcp6Row
    {
        public uint State;
        public fixed byte LocalAddress[16];
        public uint LocalScopeId;
        public uint LocalPort;
        public fixed byte RemoteAddress[16];
        public uint RemoteScopeId;
        public uint RemotePort;
    }
}
