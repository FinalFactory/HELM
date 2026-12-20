using Helm.Core.Network;
using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Network;

/// <summary>
/// Reads the kernel's socket table: netlink sock_diag when available (with tcp_info byte counters), otherwise
/// <c>{proc}/net/{tcp,tcp6,udp,udp6}</c> (no byte counters). Per protocol, a failed netlink dump (a kernel without
/// <c>udp_diag</c>, say) falls back to the procfs file. Not thread-safe.
/// </summary>
internal sealed class LinuxSocketTable : IDisposable
{
    private readonly string _procRoot;
    private readonly SockDiagSocket? _netlink;
    private byte[] _buffer = new byte[16 * 1024];

    /// <param name="procRoot">The procfs root for the fallback files.</param>
    /// <param name="useNetlink">False forces the procfs files (tests, or netlink known to be unavailable).</param>
    public LinuxSocketTable(string procRoot, bool useNetlink = true)
    {
        ArgumentNullException.ThrowIfNull(procRoot);
        _procRoot = procRoot;
        if (useNetlink)
        {
            _netlink = SockDiagSocket.TryOpen(out var errno);
            NetlinkError = errno;
        }
    }

    /// <summary>True when sock_diag is used (and so TCP byte counters are available).</summary>
    public bool UsesNetlink => _netlink is not null;

    /// <summary>Why netlink could not be opened (errno), or 0.</summary>
    public int NetlinkError { get; }

    /// <summary>Whether the procfs fallback files exist.</summary>
    public bool HasProcFiles => File.Exists(Path.Combine(_procRoot, "net", "tcp"));

    /// <summary>Replaces <paramref name="sockets"/> with every TCP and UDP socket (IPv4 and IPv6).</summary>
    /// <returns>False when nothing could be read.</returns>
    public bool ReadAll(List<RawSocket> sockets)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        sockets.Clear();
        var ok = Read(RawSocket.FamilyInet, SockDiagParser.ProtocolTcp, "tcp", sockets, withTcpInfo: true);
        ok |= Read(RawSocket.FamilyInet6, SockDiagParser.ProtocolTcp, "tcp6", sockets, withTcpInfo: true);
        ok |= Read(RawSocket.FamilyInet, SockDiagParser.ProtocolUdp, "udp", sockets, withTcpInfo: false);
        ok |= Read(RawSocket.FamilyInet6, SockDiagParser.ProtocolUdp, "udp6", sockets, withTcpInfo: false);
        return ok;
    }

    /// <summary>
    /// Replaces <paramref name="sockets"/> with the TCP sockets that move data, with their byte counters. Netlink
    /// only (the procfs files have no counters); allocation-free in steady state.
    /// </summary>
    public bool ReadTraffic(List<RawSocket> sockets)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        sockets.Clear();
        if (_netlink is null)
        {
            return false;
        }

        var ok = _netlink.TryDump(RawSocket.FamilyInet, SockDiagParser.ProtocolTcp, SockDiagParser.TrafficStates,
            withTcpInfo: true, sockets);
        ok &= _netlink.TryDump(RawSocket.FamilyInet6, SockDiagParser.ProtocolTcp, SockDiagParser.TrafficStates,
            withTcpInfo: true, sockets);
        return ok;
    }

    public void Dispose() => _netlink?.Dispose();

    private bool Read(byte family, byte protocol, string procFile, List<RawSocket> sockets, bool withTcpInfo)
    {
        if (_netlink is not null &&
            _netlink.TryDump(family, protocol, SockDiagParser.AllStates, withTcpInfo, sockets))
        {
            return true;
        }

        var path = Path.Combine(_procRoot, "net", procFile);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = 0;
            while (true)
            {
                var read = RandomAccess.Read(handle, _buffer.AsSpan(length), length);
                if (read <= 0)
                {
                    break;
                }

                length += read;
                if (length == _buffer.Length)
                {
                    Array.Resize(ref _buffer, _buffer.Length * 2);
                }
            }

            ProcNetParser.Parse(_buffer.AsSpan(0, length),
                protocol == SockDiagParser.ProtocolUdp ? TransportProtocol.Udp : TransportProtocol.Tcp, family,
                sockets);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No IPv6 (no tcp6 file), or no procfs: nothing from this one.
            return false;
        }
    }
}

/// <summary>
/// Current TCP and UDP sockets with their owning process (Analyze → Network). The owner comes from the
/// <see cref="ProcessDescriptorIndex"/>: the process holding <c>socket:[inode]</c>. Unprivileged, only the caller's
/// own processes can be searched, so other users' sockets are listed with process id 0 (unknown).
/// </summary>
/// <remarks>
/// <para>
/// Called on demand (a page is open) or at the collector's slow connection-scan cadence; allocates the result.
/// Cost: one dump per family and protocol (sock_diag, what <c>ss -tuan</c> does; about 1 ms for all four in Docker),
/// plus an owner search (<see cref="ProcessDescriptorIndex.RescanChanged"/>), at most every
/// <see cref="OwnerSearchInterval"/>, when a socket's owner is not known yet. A socket shared by several processes
/// (inherited across fork) is shown for one of them.
/// </para>
/// Thread-safe.
/// </remarks>
internal sealed class LinuxConnectionSource : INetworkConnectionSource, IDisposable
{
    /// <summary>Lower bound between owner searches triggered by sockets with an unknown owner.</summary>
    public static readonly TimeSpan OwnerSearchInterval = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly LinuxSocketTable _table;
    private readonly ProcessDescriptorIndex _index;
    private readonly List<RawSocket> _sockets = [];

    /// <param name="table">Owned: disposed with this source.</param>
    /// <param name="index">Shared; this source takes one reference and releases it on dispose.</param>
    public LinuxConnectionSource(LinuxSocketTable table, ProcessDescriptorIndex index)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(index);
        _table = table;
        _index = index.Retain();
    }

    public IReadOnlyList<NetworkConnection> GetConnections()
    {
        lock (_gate)
        {
            if (!_table.ReadAll(_sockets))
            {
                return [];
            }

            var connections = new List<NetworkConnection>(_sockets.Count);
            lock (_index.SyncRoot)
            {
                _index.Refresh(TimeSpan.FromSeconds(0.5));
                _index.ResolveOwners(_sockets, OwnerSearchInterval);

                foreach (var socket in _sockets)
                {
                    var owner = socket.Inode != 0 && _index.TryGetSocketOwner(socket.Inode, out var pid) ? pid : 0;
                    connections.Add(new NetworkConnection(socket.Protocol, socket.LocalEndPoint(),
                        socket.RemoteEndPoint(), RawSocket.ToConnectionState(socket.Protocol, socket.State), owner,
                        socket.HasBytes ? socket.BytesReceived : null, socket.HasBytes ? socket.BytesSent : null));
                }
            }

            return connections;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _table.Dispose();
            _index.Dispose();
        }
    }
}
