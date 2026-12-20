using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Network;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Network;

/// <summary>
/// Current TCP and UDP sockets (IPv4 and IPv6) with their owning process, from <c>GetExtendedTcpTable</c>
/// (TCP_TABLE_OWNER_PID_ALL) and <c>GetExtendedUdpTable</c> (UDP_TABLE_OWNER_PID). Works without elevation for every
/// process, as netstat -ano does.
/// </summary>
/// <remarks>
/// <para>
/// Per-connection bytes come from TCP extended statistics (<c>GetPerTcpConnectionEStats</c>, data counters) and only
/// when HELM runs elevated: collection must be switched on per connection with <c>SetPerTcpConnectionEStats</c>, which
/// needs administrator rights. HELM switches it on the first time it lists an established connection, so the bytes
/// count from that moment, not from the connection's start (a connection first listed reports null). Without
/// elevation both byte values are null.
/// </para>
/// <para>
/// Cost: one call per table (four) into the TCP/IP stack; ~a few hundred µs for ~1 000 sockets. Allocates the result
/// list; meant for on-demand or slow periodic scans. Thread-safe (one scan at a time).
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsConnectionSource : INetworkConnectionSource
{
    private readonly Lock _lock = new();
    private readonly bool _measureBytes;
    private byte[] _buffer = new byte[64 * 1024];

    public WindowsConnectionSource(bool measureBytes)
    {
        _measureBytes = measureBytes;
    }

    /// <summary>Whether per-connection bytes are measured (HELM runs elevated).</summary>
    public bool MeasuresBytes => _measureBytes;

    public IReadOnlyList<NetworkConnection> GetConnections()
    {
        var connections = new List<NetworkConnection>();
        lock (_lock)
        {
            if (ReadTable(tcp: true, AfInet, out var length))
            {
                ParseTcp4(_buffer.AsSpan(0, length), connections, _measureBytes ? ConnectionBytesV4 : null);
            }

            if (ReadTable(tcp: true, AfInet6, out length))
            {
                ParseTcp6(_buffer.AsSpan(0, length), connections, _measureBytes ? ConnectionBytesV6 : null);
            }

            if (ReadTable(tcp: false, AfInet, out length))
            {
                ParseUdp4(_buffer.AsSpan(0, length), connections);
            }

            if (ReadTable(tcp: false, AfInet6, out length))
            {
                ParseUdp6(_buffer.AsSpan(0, length), connections);
            }
        }

        return connections;
    }

    /// <summary>Reads one table into <see cref="_buffer"/>; false when the stack refuses (the family may be disabled).</summary>
    private bool ReadTable(bool tcp, uint family, out int length)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var size = (uint)_buffer.Length;
            uint result;
            fixed (byte* buffer = _buffer)
            {
                result = tcp
                    ? GetExtendedTcpTable(buffer, &size, 0, family, TcpTableOwnerPidAll, 0)
                    : GetExtendedUdpTable(buffer, &size, 0, family, UdpTableOwnerPid, 0);
            }

            if (result == ErrorSuccess)
            {
                length = (int)Math.Min(size, (uint)_buffer.Length);
                return true;
            }

            if (result != ErrorInsufficientBuffer)
            {
                break;
            }

            // Sockets come and go between the size query and the read: leave headroom.
            _buffer = new byte[size + (size / 4) + 1024];
        }

        length = 0;
        return false;
    }

    /// <summary>Parses a MIB_TCPTABLE_OWNER_PID. Rows past the buffer are ignored.</summary>
    internal static void ParseTcp4(ReadOnlySpan<byte> table, List<NetworkConnection> into,
        ConnectionBytes? bytes = null)
    {
        foreach (var row in Rows(table, Tcp4RowSize))
        {
            var state = ToState(BinaryPrimitives.ReadUInt32LittleEndian(row));
            var local = new IPEndPoint(new IPAddress(row.Slice(4, 4)), Port(row[8..]));
            var remote = state == ConnectionState.Listen
                ? null
                : new IPEndPoint(new IPAddress(row.Slice(12, 4)), Port(row[16..]));
            var processId = (int)BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
            var (received, sent) = state == ConnectionState.Established && bytes is not null ? bytes(row) : (null, null);
            into.Add(new NetworkConnection(TransportProtocol.Tcp, local, remote, state, processId, received, sent));
        }
    }

    /// <summary>Parses a MIB_TCP6TABLE_OWNER_PID.</summary>
    internal static void ParseTcp6(ReadOnlySpan<byte> table, List<NetworkConnection> into,
        ConnectionBytes? bytes = null)
    {
        foreach (var row in Rows(table, Tcp6RowSize))
        {
            var state = ToState(BinaryPrimitives.ReadUInt32LittleEndian(row[48..]));
            var local = new IPEndPoint(Address6(row, 0), Port(row[20..]));
            var remote = state == ConnectionState.Listen ? null : new IPEndPoint(Address6(row, 24), Port(row[44..]));
            var processId = (int)BinaryPrimitives.ReadUInt32LittleEndian(row[52..]);
            var (received, sent) = state == ConnectionState.Established && bytes is not null ? bytes(row) : (null, null);
            into.Add(new NetworkConnection(TransportProtocol.Tcp, local, remote, state, processId, received, sent));
        }
    }

    /// <summary>Parses a MIB_UDPTABLE_OWNER_PID. UDP has no remote end and no state: <see cref="ConnectionState.Bound"/>.</summary>
    internal static void ParseUdp4(ReadOnlySpan<byte> table, List<NetworkConnection> into)
    {
        foreach (var row in Rows(table, Udp4RowSize))
        {
            var local = new IPEndPoint(new IPAddress(row[..4]), Port(row[4..]));
            var processId = (int)BinaryPrimitives.ReadUInt32LittleEndian(row[8..]);
            into.Add(new NetworkConnection(TransportProtocol.Udp, local, null, ConnectionState.Bound, processId));
        }
    }

    /// <summary>Parses a MIB_UDP6TABLE_OWNER_PID.</summary>
    internal static void ParseUdp6(ReadOnlySpan<byte> table, List<NetworkConnection> into)
    {
        foreach (var row in Rows(table, Udp6RowSize))
        {
            var local = new IPEndPoint(Address6(row, 0), Port(row[20..]));
            var processId = (int)BinaryPrimitives.ReadUInt32LittleEndian(row[24..]);
            into.Add(new NetworkConnection(TransportProtocol.Udp, local, null, ConnectionState.Bound, processId));
        }
    }

    /// <summary>MIB_TCP_STATE to the platform-neutral state.</summary>
    internal static ConnectionState ToState(uint state) => state switch
    {
        1 => ConnectionState.Closed,
        2 => ConnectionState.Listen,
        3 => ConnectionState.SynSent,
        4 => ConnectionState.SynReceived,
        5 => ConnectionState.Established,
        6 => ConnectionState.FinWait1,
        7 => ConnectionState.FinWait2,
        8 => ConnectionState.CloseWait,
        9 => ConnectionState.Closing,
        10 => ConnectionState.LastAck,
        11 => ConnectionState.TimeWait,
        12 => ConnectionState.Closed, // DELETE_TCB: being removed
        _ => ConnectionState.Unknown,
    };

    /// <summary>The rows of a table that fit into it (the count is checked against the length).</summary>
    private static RowEnumerator Rows(ReadOnlySpan<byte> table, int rowSize)
    {
        if (table.Length < TableRowsOffset)
        {
            return new RowEnumerator([], rowSize, 0);
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        var fits = (uint)((table.Length - TableRowsOffset) / rowSize);
        return new RowEnumerator(table[TableRowsOffset..], rowSize, (int)Math.Min(count, fits));
    }

    /// <summary>A port stored as a DWORD whose first two bytes are the port in network byte order.</summary>
    private static int Port(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value);

    private static IPAddress Address6(ReadOnlySpan<byte> row, int offset)
    {
        var scope = BinaryPrimitives.ReadUInt32LittleEndian(row[(offset + 16)..]);
        return new IPAddress(row.Slice(offset, 16), scope);
    }

    /// <summary>Data bytes of an established IPv4 connection (row = MIB_TCPROW_OWNER_PID, whose prefix is a MIB_TCPROW).</summary>
    private static (ulong? Received, ulong? Sent) ConnectionBytesV4(ReadOnlySpan<byte> row)
    {
        fixed (byte* key = row)
        {
            return QueryBytes(key, v6: false);
        }
    }

    private static (ulong? Received, ulong? Sent) ConnectionBytesV6(ReadOnlySpan<byte> row)
    {
        var key = default(MibTcp6Row);
        key.State = BinaryPrimitives.ReadUInt32LittleEndian(row[48..]);
        row[..16].CopyTo(new Span<byte>(key.LocalAddress, 16));
        key.LocalScopeId = BinaryPrimitives.ReadUInt32LittleEndian(row[16..]);
        key.LocalPort = BinaryPrimitives.ReadUInt32LittleEndian(row[20..]);
        row.Slice(24, 16).CopyTo(new Span<byte>(key.RemoteAddress, 16));
        key.RemoteScopeId = BinaryPrimitives.ReadUInt32LittleEndian(row[40..]);
        key.RemotePort = BinaryPrimitives.ReadUInt32LittleEndian(row[44..]);
        return QueryBytes(&key, v6: true);
    }

    /// <summary>
    /// Reads the data counters of one connection; switches their collection on when it is off (needs elevation), in
    /// which case nothing is known yet.
    /// </summary>
    private static (ulong? Received, ulong? Sent) QueryBytes(void* key, bool v6)
    {
        byte enabled = 0;
        TcpEstatsDataRod rod;
        var result = v6
            ? GetPerTcp6ConnectionEStats(key, TcpConnectionEstatsData, &enabled, 0, 1, null, 0, 0, (byte*)&rod, 0,
                (uint)sizeof(TcpEstatsDataRod))
            : GetPerTcpConnectionEStats(key, TcpConnectionEstatsData, &enabled, 0, 1, null, 0, 0, (byte*)&rod, 0,
                (uint)sizeof(TcpEstatsDataRod));
        if (result == ErrorSuccess && enabled != 0)
        {
            return (rod.DataBytesIn, rod.DataBytesOut);
        }

        if (result == ErrorSuccess)
        {
            byte enable = 1;
            _ = v6
                ? SetPerTcp6ConnectionEStats(key, TcpConnectionEstatsData, &enable, 0, 1, 0)
                : SetPerTcpConnectionEStats(key, TcpConnectionEstatsData, &enable, 0, 1, 0);
        }

        return (null, null);
    }

    /// <summary>Reads the bytes of one established TCP row; the span is the raw table row.</summary>
    internal delegate (ulong? Received, ulong? Sent) ConnectionBytes(ReadOnlySpan<byte> row);

    internal ref struct RowEnumerator(ReadOnlySpan<byte> rows, int rowSize, int count)
    {
        private readonly ReadOnlySpan<byte> _rows = rows;
        private int _index = -1;

        public readonly ReadOnlySpan<byte> Current => _rows.Slice(_index * rowSize, rowSize);

        public readonly RowEnumerator GetEnumerator() => this;

        public bool MoveNext() => ++_index < count;
    }
}
