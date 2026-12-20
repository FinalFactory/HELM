using Helm.Core.Processes;
using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Network;

/// <summary>
/// Per-process network traffic on Linux: the TCP byte counters of every socket (sock_diag with <c>tcp_info</c>:
/// <c>tcpi_bytes_received</c>, and <c>tcpi_bytes_sent</c> minus <c>tcpi_bytes_retrans</c>), summed per owning process
/// into cumulative counters.
/// </summary>
/// <remarks>
/// <para>
/// <b>Approximation.</b> Each read adds every socket's growth since the previous read to its process's total, so the
/// totals only grow. A socket that closes between two reads loses the bytes it moved after the earlier read (its
/// counters vanish with it); a socket first seen with bytes on it (it existed before HELM, or was opened and used
/// within one interval) adds them all at once. UDP has no per-socket byte counters in the kernel, so UDP traffic
/// (DNS, QUIC/HTTP3, games, VoIP) is not included: "TCP only". Sent bytes are payload sent once (retransmissions
/// excluded), received bytes are payload received; headers are not counted.
/// </para>
/// <para>
/// <b>Owners</b> come from the <see cref="ProcessDescriptorIndex"/> (<c>socket:[inode]</c> links). A socket opened
/// by an already scanned process is found when that process's descriptor count changes (checked every
/// <see cref="ProcessDescriptorIndex.ChangeCheckInterval"/>, or at once when an owner is missing, at most every
/// <see cref="OwnerSearchInterval"/>); until then its bytes wait in the socket's own counters and are added once
/// the owner is known, so totals stay right but the rate shows them late. A counted socket whose owner goes missing
/// (the recorded holder of a shared socket closed its copy) keeps its baseline, so only its growth is added later.
/// Processes whose descriptors cannot be read (other users' without root) and processes in another network namespace
/// (containers) are absent from the result: unknown, not 0.
/// </para>
/// <para>
/// <b>Cost per read:</b> two sock_diag dumps (IPv4, IPv6) of the data-moving TCP sockets, a dictionary lookup per
/// socket, and the descriptor index upkeep (new processes; rescans as above). Each dump walks the kernel's whole
/// TCP hash table whatever the socket count: about 0.35 ms per dump measured in Docker (WSL2 kernel 6.18), so about
/// 0.7 ms per read. Allocation-free in steady state.
/// </para>
/// Sampling thread only.
/// </remarks>
internal sealed class LinuxProcessNetworkSource : IProcessMetricSource, IDisposable
{
    /// <summary>Lower bound between owner searches triggered by sockets with an unknown owner.</summary>
    public static readonly TimeSpan OwnerSearchInterval = TimeSpan.FromSeconds(5);

    private readonly Func<List<RawSocket>, bool> _readTraffic;
    private readonly IDisposable? _table;
    private readonly ProcessDescriptorIndex _index;
    private readonly List<RawSocket> _sockets = [];
    private readonly Dictionary<ulong, SocketCounters> _previous = [];
    private readonly Dictionary<int, ProcessTraffic> _totals = [];
    private uint _generation;

    /// <param name="table">Owned: disposed with this source.</param>
    /// <param name="index">Shared; this source takes one reference and releases it on dispose.</param>
    public LinuxProcessNetworkSource(LinuxSocketTable table, ProcessDescriptorIndex index)
        : this((table ?? throw new ArgumentNullException(nameof(table))).ReadTraffic, table, index)
    {
    }

    /// <summary>Test entry: the socket dump is <paramref name="readTraffic"/>.</summary>
    internal LinuxProcessNetworkSource(Func<List<RawSocket>, bool> readTraffic, IDisposable? owned,
        ProcessDescriptorIndex index)
    {
        ArgumentNullException.ThrowIfNull(readTraffic);
        ArgumentNullException.ThrowIfNull(index);
        _readTraffic = readTraffic;
        _table = owned;
        _index = index.Retain();
    }

    public ProcessFields Fields => ProcessFields.Network;

    /// <summary>
    /// Without root only this user's sockets have a known owner, so a process missing here may still have traffic:
    /// unknown, not zero.
    /// </summary>
    public bool AbsentMeansUnknown => !Environment.IsPrivilegedProcess;

    public bool Read(Dictionary<int, ProcessMetrics> metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        metrics.Clear();
        if (!_readTraffic(_sockets))
        {
            return false;
        }

        _generation++;
        lock (_index.SyncRoot)
        {
            _index.Refresh(TimeSpan.FromSeconds(0.5));
            _index.ResolveOwners(_sockets, OwnerSearchInterval);
            Accumulate();

            foreach (var scan in _index.Processes.Values)
            {
                if (!scan.Readable || !_index.SharesNetworkNamespace(scan))
                {
                    continue;
                }

                var total = _totals.TryGetValue(scan.ProcessId, out var traffic) && traffic.Epoch == scan.Epoch
                    ? traffic
                    : default;
                metrics[scan.ProcessId] = new ProcessMetrics
                {
                    GpuPercent = double.NaN,
                    NetworkReceivedBytes = total.Received,
                    NetworkSentBytes = total.Sent,
                };
            }

            // Processes that exited.
            foreach (var pid in _totals.Keys)
            {
                if (!_index.Processes.ContainsKey(pid))
                {
                    _totals.Remove(pid);
                }
            }
        }

        foreach (var (inode, counters) in _previous)
        {
            if (counters.Generation != _generation)
            {
                _previous.Remove(inode);
            }
        }

        return true;
    }

    public void Dispose()
    {
        _table?.Dispose();
        _index.Dispose();
    }

    /// <summary>Adds each owned socket's growth since the previous read to its process's totals.</summary>
    private void Accumulate()
    {
        foreach (var socket in _sockets)
        {
            if (!socket.HasBytes || socket.Inode == 0)
            {
                continue;
            }

            if (!_index.TryGetSocketOwner(socket.Inode, out var pid) ||
                !_index.Processes.TryGetValue(pid, out var scan))
            {
                // Unknown owner: its counters keep growing in the kernel and are counted once the owner is known. A
                // socket counted before keeps its baseline (the last counted values) alive, so only the growth since
                // then is added when the owner is found again, never the socket's whole lifetime a second time.
                ref var kept = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_previous,
                    socket.Inode);
                if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref kept))
                {
                    kept = kept with { Generation = _generation };
                }

                continue;
            }

            ulong received = socket.BytesReceived;
            ulong sent = socket.BytesSent;
            // Counters only grow while a socket lives; smaller ones mean a new socket with the same inode. A socket
            // shared by two processes (inherited across fork) may change owner between rescans: only its growth
            // moves to the new owner, nothing is counted twice.
            if (_previous.TryGetValue(socket.Inode, out var before) && socket.BytesReceived >= before.Received &&
                socket.BytesSent >= before.Sent)
            {
                received = socket.BytesReceived - before.Received;
                sent = socket.BytesSent - before.Sent;
            }

            _previous[socket.Inode] = new SocketCounters(socket.BytesReceived, socket.BytesSent, _generation);
            ref var total = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_totals, pid,
                out var exists);
            if (!exists || total.Epoch != scan.Epoch)
            {
                total = new ProcessTraffic(scan.Epoch, 0, 0);
            }

            total = total with { Received = total.Received + received, Sent = total.Sent + sent };
        }
    }

    /// <summary>A socket's counters at the previous read.</summary>
    private readonly record struct SocketCounters(ulong Received, ulong Sent, uint Generation);

    /// <summary>Cumulative traffic of one process instance (pid + epoch).</summary>
    private readonly record struct ProcessTraffic(int Epoch, ulong Received, ulong Sent);
}
