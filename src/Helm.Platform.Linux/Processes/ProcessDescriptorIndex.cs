using System.Diagnostics;

namespace Helm.Platform.Linux.Processes;

/// <summary>
/// What the descriptor tables (<c>{proc}/&lt;pid&gt;/fd/</c>) say about each process: which sockets it holds (by
/// inode, to find the owner of a connection) and which GPU device descriptors it has open (to read their DRM
/// <c>fdinfo</c>). Shared by the per-process GPU and network sources and the connection list.
/// </summary>
/// <remarks>
/// <para>
/// <b>Cost.</b> Scanning a process lists its <c>fd/</c> directory and reads every link: measured 3 to 7 µs per
/// descriptor in Docker on WSL2 (kernel 6.18, 9950X3D, 2026-10-11), so a desktop with 20 000 descriptors would need
/// about 100 ms for a full pass. Hence a process is scanned when first seen and afterwards only when its descriptor
/// count changed: since Linux 6.2, <c>statx</c> of <c>fd/</c> returns the count as the size (2.3 µs per process, no
/// per-descriptor work), checked at most every <see cref="ChangeCheckInterval"/>, plus a rescan every
/// <see cref="MaximumAge"/> for a table that changed without changing its size. Older kernels report no count:
/// processes are then rescanned every <see cref="FallbackRescanInterval"/> (staggered), which costs a full pass per
/// interval. A socket whose owner is unknown makes callers ask for <see cref="RescanChanged"/> earlier (throttled).
/// </para>
/// <para>
/// <b>Permissions.</b> The <c>fd/</c> directory of a process is readable with ptrace-read access: the caller's own
/// processes (unless non-dumpable) and, as root, all. Other processes are <see cref="ProcessScan.Readable"/> = false;
/// nothing about them is known, which callers report as unavailable, not as zero.
/// </para>
/// Thread-safe through <see cref="SyncRoot"/>: every member must be called with it held, so the sampling thread
/// (metric sources) and an on-demand caller (connection list) can share one index.
/// </remarks>
internal sealed class ProcessDescriptorIndex : IDisposable
{
    /// <summary>How often descriptor counts are compared to notice changed tables.</summary>
    public static readonly TimeSpan ChangeCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>A table is read again after this long even if its count stayed the same.</summary>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(5);

    /// <summary>Rescan interval on kernels before 6.2, which do not report descriptor counts.</summary>
    public static readonly TimeSpan FallbackRescanInterval = TimeSpan.FromSeconds(30);

    private readonly ProcDirectory _proc;
    private readonly Dictionary<int, ProcessScan> _processes = [];
    private readonly Dictionary<ulong, int> _socketOwners = [];

    // Sockets still without an owner after a full rescan (kernel sockets, descriptors passed away, another user's
    // process): they do not trigger further rescans. Rebuilt from the latest socket list.
    private HashSet<ulong> _unresolvable = [];
    private HashSet<ulong> _stillUnresolvable = [];
    private readonly List<int> _processIds = [];
    private readonly Func<long> _timestamp;
    private byte[] _buffer = new byte[1024];
    private uint _generation;
    private long _lastListed = long.MinValue;
    private long _lastChangeCheck = long.MinValue;
    private int _owners = 1;

    private ProcessDescriptorIndex(ProcDirectory proc, bool isPrivileged, uint userId, Func<long>? timestamp)
    {
        _proc = proc;
        IsPrivileged = isPrivileged;
        UserId = userId;
        _timestamp = timestamp ?? Stopwatch.GetTimestamp;
        OwnNetworkNamespace = ReadOwnNetworkNamespace(proc.Root);
    }

    /// <summary>Held while calling any member and while reading <see cref="Processes"/> entries.</summary>
    public Lock SyncRoot { get; } = new();

    /// <summary>True when every process's descriptors are readable (root); otherwise only the caller's own.</summary>
    public bool IsPrivileged { get; }

    /// <summary>The effective user id of this process.</summary>
    public uint UserId { get; }

    /// <summary>
    /// Inode of this process's network namespace (<c>net:[…]</c>), or 0 when unknown. sock_diag and
    /// <c>/proc/net</c> only show sockets of this namespace; processes in another one (containers) are unknown.
    /// </summary>
    public ulong OwnNetworkNamespace { get; }

    /// <summary>
    /// Whether the owner of a socket of user <paramref name="socketUserId"/> can be found at all: root reads every
    /// descriptor table, others only their own processes'.
    /// </summary>
    public bool CanResolveOwner(uint socketUserId) => IsPrivileged || socketUserId == UserId;

    /// <summary>The procfs root, also used for <c>fdinfo</c> reads (only with <see cref="SyncRoot"/> held).</summary>
    public ProcDirectory Proc => _proc;

    /// <summary>Every listed process, keyed by pid (enumerate with <see cref="SyncRoot"/> held).</summary>
    public Dictionary<int, ProcessScan> Processes => _processes;

    /// <summary>
    /// Stopwatch timestamp of the last owner search for unknown sockets (<see cref="ResolveOwners"/>), or
    /// <see cref="long.MinValue"/>.
    /// </summary>
    public long LastOwnerSearch { get; private set; } = long.MinValue;

    /// <summary>
    /// Whether the kernel reports descriptor counts (6.2+); null until a readable process was checked.
    /// </summary>
    public bool? CountsDescriptors { get; private set; }

    /// <summary>Number of process scans so far (tests and cost accounting).</summary>
    public long ScanCount { get; private set; }

    /// <param name="options">The procfs root.</param>
    /// <param name="userId">Null: the effective user id (root, 0, sees every process).</param>
    /// <param name="allowNative">False forces the portable path (tests).</param>
    /// <param name="timestamp">Clock in <see cref="Stopwatch"/> units (tests).</param>
    public static ProcessDescriptorIndex? TryCreate(LinuxPlatformOptions options, uint? userId = null,
        bool allowNative = true, Func<long>? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var proc = ProcDirectory.TryOpen(options.ProcRoot, allowNative);
        if (proc is null)
        {
            return null;
        }

        var uid = userId ?? (ProcessNative.IsSupported ? ProcessNative.GetEffectiveUserId() : 0);
        return new ProcessDescriptorIndex(proc, uid == 0, uid, timestamp);
    }

    /// <summary>"net:[4026531840]" → 4026531840.</summary>
    internal static bool TryParseNamespace(ReadOnlySpan<byte> target, out ulong inode)
    {
        inode = 0;
        return target.StartsWith("net:["u8) && target.Length > "net:[]"u8.Length && target[^1] == (byte)']' &&
            IO.Ascii.TryParseUInt64(target["net:["u8.Length..^1], out inode);
    }

    private static ulong ReadOwnNetworkNamespace(string root)
    {
        var path = Path.Combine(root, "self", "ns", "net");
        try
        {
            var text = new FileInfo(path).LinkTarget ?? File.ReadAllText(path).Trim();
            return TryParseNamespace(System.Text.Encoding.UTF8.GetBytes(text), out var inode) ? inode : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fixture trees have no "self": unknown, and every process counts as being in this namespace.
            return 0;
        }
    }

    /// <summary>
    /// Lists the processes (at most every <paramref name="listInterval"/>), forgets exited ones, scans new ones and,
    /// at most every <see cref="ChangeCheckInterval"/>, rescans those whose table changed
    /// (<see cref="RescanChanged"/>). Allocation-free in steady state on the native path; a new process allocates its
    /// entry.
    /// </summary>
    public void Refresh(TimeSpan listInterval = default)
    {
        var now = _timestamp();
        if (_lastListed != long.MinValue && Elapsed(_lastListed, now) < listInterval)
        {
            return;
        }

        if (!_proc.TryListProcessIds(_processIds))
        {
            return;
        }

        _lastListed = now;
        _generation++;
        foreach (var pid in _processIds)
        {
            if (!_processes.TryGetValue(pid, out var scan))
            {
                scan = new ProcessScan(pid);
                _processes.Add(pid, scan);
                Scan(scan, now);
            }

            scan.Generation = _generation;
        }

        foreach (var (pid, scan) in _processes)
        {
            if (scan.Generation != _generation)
            {
                Forget(scan);
                _processes.Remove(pid);
            }
        }

        if (_lastChangeCheck == long.MinValue || Elapsed(_lastChangeCheck, now) >= ChangeCheckInterval)
        {
            RescanChanged();
        }
    }

    /// <summary>
    /// Rescans the readable processes whose descriptor count changed since their last scan, or that were last
    /// scanned more than <see cref="MaximumAge"/> ago; on kernels without counts, those older than
    /// <see cref="FallbackRescanInterval"/>. Other users' processes (not readable) are left alone.
    /// </summary>
    public void RescanChanged()
    {
        var now = _timestamp();
        _lastChangeCheck = now;
        var maximumAge = Ticks(MaximumAge);
        var fallback = Ticks(FallbackRescanInterval);
        foreach (var scan in _processes.Values)
        {
            if (!scan.Readable)
            {
                continue;
            }

            var count = CountsDescriptors is false ? -1 : _proc.CountDescriptors(scan.ProcessId);
            if (count < 0)
            {
                if (now - scan.LastScan > fallback + Stagger(scan.ProcessId, fallback))
                {
                    Scan(scan, now);
                }
            }
            else if (count != scan.DescriptorCount || now - scan.LastScan > maximumAge)
            {
                Scan(scan, now);
            }
        }
    }

    /// <summary>Rescans every known process now. A full pass: tests and kernels without descriptor counts.</summary>
    public void RescanAll()
    {
        var now = _timestamp();
        foreach (var scan in _processes.Values)
        {
            Scan(scan, now);
        }
    }

    /// <summary>
    /// Makes sure the owners of <paramref name="sockets"/> are known as far as possible: when a socket that this
    /// user could resolve has no known owner (opened after its process was scanned), the changed processes are
    /// rescanned (<see cref="RescanChanged"/>; every process on kernels without descriptor counts), at most every
    /// <paramref name="minimumInterval"/>. Sockets that stay unknown after that do not trigger another search.
    /// </summary>
    public void ResolveOwners(List<Network.RawSocket> sockets, TimeSpan minimumInterval)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        var unknown = false;
        _stillUnresolvable.Clear();
        foreach (var socket in sockets)
        {
            if (socket.Inode == 0 || _socketOwners.ContainsKey(socket.Inode) || !CanResolveOwner(socket.UserId))
            {
                continue;
            }

            if (_unresolvable.Contains(socket.Inode))
            {
                _stillUnresolvable.Add(socket.Inode);
            }
            else
            {
                unknown = true;
            }
        }

        (_unresolvable, _stillUnresolvable) = (_stillUnresolvable, _unresolvable);
        var now = _timestamp();
        if (!unknown || (LastOwnerSearch != long.MinValue && Elapsed(LastOwnerSearch, now) < minimumInterval))
        {
            return;
        }

        LastOwnerSearch = now;
        if (CountsDescriptors is false)
        {
            RescanAll();
        }
        else
        {
            RescanChanged();
        }

        foreach (var socket in sockets)
        {
            if (socket.Inode != 0 && !_socketOwners.ContainsKey(socket.Inode) && CanResolveOwner(socket.UserId))
            {
                _unresolvable.Add(socket.Inode);
            }
        }
    }

    /// <summary>Whether a process's sockets are in the namespace HELM's socket dumps cover.</summary>
    public bool SharesNetworkNamespace(ProcessScan scan)
    {
        ArgumentNullException.ThrowIfNull(scan);
        return OwnNetworkNamespace == 0 || scan.NetworkNamespace == 0 || scan.NetworkNamespace == OwnNetworkNamespace;
    }

    /// <summary>The process holding the socket with this inode, as of the last scan of that process.</summary>
    public bool TryGetSocketOwner(ulong inode, out int processId) => _socketOwners.TryGetValue(inode, out processId);

    /// <summary>Seconds from <paramref name="from"/> to <paramref name="to"/> (Stopwatch timestamps).</summary>
    public static TimeSpan Elapsed(long from, long to) =>
        TimeSpan.FromSeconds((to - from) / (double)Stopwatch.Frequency);

    /// <summary>Adds an owner: the index closes its procfs handle when the last owner disposes it.</summary>
    public ProcessDescriptorIndex Retain()
    {
        lock (SyncRoot)
        {
            ObjectDisposedException.ThrowIf(_owners == 0, this);
            _owners++;
            return this;
        }
    }

    public void Dispose()
    {
        lock (SyncRoot)
        {
            if (_owners > 0 && --_owners == 0)
            {
                _proc.Dispose();
            }
        }
    }

    /// <summary>Spreads periodic rescans: up to an extra half interval, fixed per pid.</summary>
    private static long Stagger(int pid, long rescanTicks) => rescanTicks / 2 * (pid % 16) / 16;

    private static long Ticks(TimeSpan interval) => (long)(interval.TotalSeconds * Stopwatch.Frequency);

    private void Scan(ProcessScan scan, long now)
    {
        ScanCount++;
        scan.LastScan = now;
        var startTicks = ReadStartTicks(scan.ProcessId);
        if (startTicks != scan.StartTicks)
        {
            // New process, or the pid was reused: forget what belonged to the old one.
            Forget(scan);
            scan.StartTicks = startTicks;
            scan.Epoch++;
        }

        // Counted before listing, so the next check compares like with like. The first readable process decides
        // whether this kernel reports counts at all (6.2+).
        scan.DescriptorCount = CountsDescriptors is false ? -1 : _proc.CountDescriptors(scan.ProcessId);
        scan.VisitedDescriptors = 0;
        var visitor = new Collector(scan, this);
        var oldSockets = scan.Sockets.Count;
        scan.GpuDescriptors.Clear();
        scan.HasProprietaryGpuDevice = false;
        var status = _proc.ListDescriptors(scan.ProcessId, ref visitor);
        scan.Readable = status == ProcFileStatus.Ok;
        if (scan.Readable && CountsDescriptors is null && scan.VisitedDescriptors > 0)
        {
            // A table with entries but no count: the kernel does not report counts (before 6.2). Empty tables
            // (kernel threads, zombies) report 0 either way and decide nothing.
            CountsDescriptors = scan.DescriptorCount >= 0;
        }
        scan.NetworkNamespace = scan.Readable &&
            _proc.ReadLink(scan.ProcessId, "ns/net"u8, out var link) == ProcFileStatus.Ok &&
            TryParseNamespace(link, out var namespaceInode)
                ? namespaceInode
                : 0;

        // Sockets seen before this scan that are gone now: drop their owner entries.
        var kept = 0;
        for (var i = 0; i < scan.Sockets.Count; i++)
        {
            var socket = scan.Sockets[i];
            if (i >= oldSockets || socket.Generation == scan.SocketGeneration)
            {
                scan.Sockets[kept++] = socket;
            }
            else if (_socketOwners.TryGetValue(socket.Inode, out var owner) && owner == scan.ProcessId)
            {
                _socketOwners.Remove(socket.Inode);
            }
        }

        scan.Sockets.RemoveRange(kept, scan.Sockets.Count - kept);
        scan.SocketGeneration++;
    }

    private ulong ReadStartTicks(int pid) =>
        _proc.ReadOnce(pid, PidFile.Stat, ref _buffer, out var length) == ProcFileStatus.Ok &&
        ProcPidParser.TryParseStat(_buffer.AsSpan(0, length), out var stat)
            ? stat.StartTicks
            : 0;

    private void Forget(ProcessScan scan)
    {
        foreach (var socket in scan.Sockets)
        {
            if (_socketOwners.TryGetValue(socket.Inode, out var owner) && owner == scan.ProcessId)
            {
                _socketOwners.Remove(socket.Inode);
            }
        }

        scan.Sockets.Clear();
        scan.GpuDescriptors.Clear();
        scan.HasProprietaryGpuDevice = false;
        scan.Readable = false;
    }

    /// <summary>Classifies each descriptor link of one process.</summary>
    private readonly struct Collector(ProcessScan scan, ProcessDescriptorIndex index) : IDescriptorVisitor
    {
        public void Visit(int descriptor, ReadOnlySpan<byte> target)
        {
            scan.VisitedDescriptors++;
            if (DescriptorTarget.TryParseSocketInode(target, out var inode))
            {
                // Found again: mark it current. Linear search: a process holds few sockets compared with a scan's
                // cost, and a socket list per process keeps "which ones vanished" cheap.
                var sockets = scan.Sockets;
                var found = false;
                for (var i = 0; i < sockets.Count; i++)
                {
                    if (sockets[i].Inode == inode)
                    {
                        sockets[i] = new SocketEntry(inode, scan.SocketGeneration);
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    sockets.Add(new SocketEntry(inode, scan.SocketGeneration));
                }

                index._socketOwners[inode] = scan.ProcessId;
            }
            else if (DescriptorTarget.IsDrmDevice(target))
            {
                scan.GpuDescriptors.Add(descriptor);
            }
            else if (DescriptorTarget.IsProprietaryGpuDevice(target))
            {
                scan.HasProprietaryGpuDevice = true;
            }
        }
    }
}

/// <summary>One process as last scanned by <see cref="ProcessDescriptorIndex"/>.</summary>
internal sealed class ProcessScan(int processId)
{
    public int ProcessId { get; } = processId;

    /// <summary>Start time in clock ticks after boot (field 22 of stat), 0 when unreadable.</summary>
    public ulong StartTicks { get; set; }

    /// <summary>Incremented whenever the pid turned out to be a different process (new start time).</summary>
    public int Epoch { get; set; }

    /// <summary>Its descriptor table could be read at the last scan.</summary>
    public bool Readable { get; set; }

    /// <summary>Inode of its network namespace, or 0 when unknown.</summary>
    public ulong NetworkNamespace { get; set; }

    /// <summary>Stopwatch timestamp of the last scan.</summary>
    public long LastScan { get; set; }

    /// <summary>Descriptor count at the last scan (Linux 6.2+), or -1.</summary>
    public long DescriptorCount { get; set; } = -1;

    /// <summary>Descriptors seen by the last scan.</summary>
    public int VisitedDescriptors { get; set; }

    /// <summary>Descriptors that point at a DRM device (<c>/dev/dri/card*</c>, <c>/dev/dri/renderD*</c>).</summary>
    public List<int> GpuDescriptors { get; } = [];

    /// <summary>
    /// Holds a GPU device without DRM usage statistics (NVIDIA's proprietary <c>/dev/nvidia*</c>): its GPU use is
    /// unknown here, not zero.
    /// </summary>
    public bool HasProprietaryGpuDevice { get; set; }

    /// <summary>Socket inodes it held at the last scan.</summary>
    public List<SocketEntry> Sockets { get; } = [];

    internal uint SocketGeneration { get; set; }

    internal uint Generation { get; set; }
}

/// <summary>A socket inode and the scan generation it was last seen in.</summary>
internal readonly record struct SocketEntry(ulong Inode, uint Generation);

/// <summary>Parses the targets of <c>{proc}/&lt;pid&gt;/fd/&lt;n&gt;</c> links.</summary>
internal static class DescriptorTarget
{
    /// <summary>"socket:[12345]" → 12345.</summary>
    public static bool TryParseSocketInode(ReadOnlySpan<byte> target, out ulong inode)
    {
        inode = 0;
        return target.StartsWith("socket:["u8) && target.Length > "socket:[]"u8.Length && target[^1] == (byte)']' &&
            IO.Ascii.TryParseUInt64(target["socket:["u8.Length..^1], out inode);
    }

    /// <summary>
    /// A DRM device node: <c>/dev/dri/cardN</c> or <c>/dev/dri/renderDN</c> (not <c>by-path</c> links).
    /// </summary>
    public static bool IsDrmDevice(ReadOnlySpan<byte> target)
    {
        if (!target.StartsWith("/dev/dri/"u8))
        {
            return false;
        }

        var name = target["/dev/dri/"u8.Length..];
        var digits = name.StartsWith("renderD"u8) ? name["renderD"u8.Length..]
            : name.StartsWith("card"u8) ? name["card"u8.Length..]
            : default;
        return !digits.IsEmpty && !digits.ContainsAnyExceptInRange((byte)'0', (byte)'9');
    }

    /// <summary>
    /// NVIDIA's proprietary device nodes (<c>/dev/nvidia0</c>, <c>/dev/nvidiactl</c>, <c>/dev/nvidia-uvm</c>).
    /// </summary>
    public static bool IsProprietaryGpuDevice(ReadOnlySpan<byte> target) => target.StartsWith("/dev/nvidia"u8);
}
