using System.Diagnostics;
using Helm.Core.Processes;
using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Gpu;

/// <summary>
/// Per-process GPU use from DRM client statistics: <c>{proc}/&lt;pid&gt;/fdinfo/&lt;fd&gt;</c> of every descriptor
/// that points at <c>/dev/dri/*</c> (amdgpu, i915, xe and other drivers that follow
/// Documentation/gpu/drm-usage-stats.rst). Like Task Manager's GPU column: the busiest engine of the busiest GPU,
/// with its engine type; dedicated memory is VRAM, shared is GTT/system memory mapped for the GPU.
/// </summary>
/// <remarks>
/// <para>
/// <b>Utilization</b> is the delta of an engine's busy nanoseconds over the elapsed time (divided by the engine
/// capacity), or for xe the delta of busy cycles over the delta of total cycles. Clients are deduplicated by
/// (<c>drm-pdev</c>, <c>drm-client-id</c>): descriptors from <c>dup()</c> or passed to another process share a client
/// and count once, for the first process seen. A process's first sample has no previous value: its GPU use is NaN
/// until the next read.
/// </para>
/// <para>
/// <b>Cost.</b> Only processes with a DRM descriptor are read each time: one open-read-close of a small
/// <c>fdinfo</c> file per DRM descriptor (a few µs). Which descriptors are DRM is learned from the
/// <see cref="ProcessDescriptorIndex"/> (one <c>readlinkat</c> per descriptor when a process is first seen, then
/// again when its descriptor count changes), so a process that opens the GPU later is noticed within
/// <see cref="ProcessDescriptorIndex.ChangeCheckInterval"/> (on kernels before 6.2 within
/// <see cref="ProcessDescriptorIndex.FallbackRescanInterval"/>).
/// </para>
/// <para>
/// <b>Honesty.</b> Processes whose descriptors cannot be read (other users' without root) are absent: unknown. So
/// are processes holding NVIDIA's proprietary <c>/dev/nvidia*</c> devices (no DRM statistics; NVML may know) and DRM
/// clients whose driver writes no statistics. A readable process without any GPU descriptor uses 0 %: it cannot
/// submit GPU work.
/// </para>
/// Sampling thread only.
/// </remarks>
internal sealed class LinuxProcessGpuSource : IProcessMetricSource, IDisposable
{
    /// <summary>Marks a client key made from a descriptor number (drivers without <c>drm-client-id</c>).</summary>
    private const ulong NoClientId = 1UL << 63;

    private readonly ProcessDescriptorIndex _index;
    private readonly Func<long> _timestamp;
    private readonly DrmNameTable _names = new();
    private readonly DrmClientUsage _usage = new();
    private readonly Dictionary<ClientKey, ClientState> _clients = [];
    private readonly HashSet<SharedClient> _seenThisRead = [];
    // Reused sorted PID list so shared DRM clients (SCM_RIGHTS) deterministically credit the lowest PID regardless
    // of /proc filesystem enumeration order.
    private int[] _sortedPids = [];
    // Utilization of one process per (device, engine), summed over its clients.
    private int[] _cellDevice = new int[16];
    private int[] _cellEngine = new int[16];
    private double[] _cellBusy = new double[16];
    private int _cellCount;
    private byte[] _buffer = new byte[4096];
    private uint _generation;

    /// <param name="index">Shared; this source takes one reference and releases it on dispose.</param>
    /// <param name="timestamp">Clock in <see cref="Stopwatch"/> units (tests).</param>
    public LinuxProcessGpuSource(ProcessDescriptorIndex index, Func<long>? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        _index = index.Retain();
        _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    }

    public void Dispose() => _index.Dispose();

    public ProcessFields Fields => ProcessFields.Gpu;

    /// <summary>Engine and device names seen so far (tests).</summary>
    internal DrmNameTable Names => _names;

    public bool Read(Dictionary<int, ProcessMetrics> metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        metrics.Clear();
        _generation++;
        _seenThisRead.Clear();
        lock (_index.SyncRoot)
        {
            _index.Refresh(TimeSpan.FromSeconds(0.5));
            var now = _timestamp();
            var count = _index.Processes.Count;
            if (_sortedPids.Length < count)
            {
                _sortedPids = new int[count];
            }

            _index.Processes.Keys.CopyTo(_sortedPids, 0);
            Array.Sort(_sortedPids, 0, count);
            for (var i = 0; i < count; i++)
            {
                var scan = _index.Processes[_sortedPids[i]];
                if (!scan.Readable || scan.HasProprietaryGpuDevice)
                {
                    continue;
                }

                if (scan.GpuDescriptors.Count == 0)
                {
                    metrics[scan.ProcessId] = new ProcessMetrics { GpuPercent = 0 };
                    continue;
                }

                if (TryReadProcess(scan, now, out var values))
                {
                    metrics[scan.ProcessId] = values;
                }
            }
        }

        // Clients not seen in this read are closed (or their process exited).
        foreach (var (key, state) in _clients)
        {
            if (state.Generation != _generation)
            {
                _clients.Remove(key);
            }
        }

        return true;
    }

    private bool TryReadProcess(ProcessScan scan, long now, out ProcessMetrics values)
    {
        values = default;
        _cellCount = 0;
        var clients = 0;
        var counted = 0;
        var anyPrevious = false;
        ulong dedicated = 0;
        ulong shared = 0;
        foreach (var descriptor in scan.GpuDescriptors)
        {
            if (_index.Proc.ReadFdInfo(scan.ProcessId, descriptor, ref _buffer, out var length) !=
                ProcFileStatus.Ok ||
                !DrmFdInfoParser.TryParse(_buffer.AsSpan(0, length), _names, _usage))
            {
                // Closed since the scan, or a driver without statistics.
                continue;
            }

            clients++;
            if (_usage.HasClientId && !_seenThisRead.Add(new SharedClient(_usage.Device, _usage.ClientId)))
            {
                // Another descriptor (here or in another process) of the same client was counted already.
                continue;
            }

            counted++;
            dedicated += _usage.MemoryBytes(_names, DrmRegionKind.Dedicated);
            shared += _usage.MemoryBytes(_names, DrmRegionKind.Shared);
            var clientId = _usage.HasClientId ? _usage.ClientId : NoClientId | (uint)descriptor;
            anyPrevious |= AddRates(new ClientKey(scan.ProcessId, scan.Epoch, _usage.Device, clientId), now);
        }

        if (clients == 0)
        {
            return false;
        }

        values.GpuDedicatedBytes = dedicated;
        values.GpuSharedBytes = shared;
        if (!anyPrevious)
        {
            // First sample of every client: no rate yet. Only clients counted for another process: nothing here.
            values.GpuPercent = counted == 0 ? 0 : double.NaN;
            return true;
        }

        // The busiest engine of the busiest GPU is the busiest (device, engine) cell. No cell: idle clients.
        values.GpuPercent = 0;
        for (var i = 0; i < _cellCount; i++)
        {
            if (values.GpuEngine is null || _cellBusy[i] > values.GpuPercent)
            {
                values.GpuPercent = Math.Clamp(_cellBusy[i], 0, 100);
                values.GpuEngine = _names.EngineDisplayName(_cellEngine[i]);
            }
        }

        return true;
    }

    /// <summary>
    /// Adds this client's engine utilization since its previous sample to the process's cells.
    /// </summary>
    /// <returns>True when the client had a previous sample (its rates, possibly all idle, are known).</returns>
    private bool AddRates(ClientKey key, long now)
    {
        if (!_clients.TryGetValue(key, out var state))
        {
            state = new ClientState();
            _clients.Add(key, state);
        }

        state.Generation = _generation;
        state.EnsureCapacity(_names.EngineCount);
        var elapsedNs = state.Timestamp == 0 ? 0 : (now - state.Timestamp) * 1e9 / Stopwatch.Frequency;
        var hasPrevious = elapsedNs > 0;
        for (var slot = 0; slot < _usage.EngineCount; slot++)
        {
            var engine = _usage.Engines[slot];
            var busy = _usage.Busy[slot];
            var total = _usage.TotalCycles[slot];
            if (hasPrevious)
            {
                // An engine missing from the previous sample of a known client was idle until now: amdgpu leaves
                // out engines a client never used. A counter that went backwards (driver reset) adds nothing.
                var previousBusy = state.Seen[engine] ? state.Busy[engine] : 0;
                var delta = busy >= previousBusy ? busy - previousBusy : 0;
                double percent;
                if (_usage.Counters[slot] == DrmEngineCounter.Cycles)
                {
                    var totalDelta = state.Seen[engine] && total > state.Total[engine]
                        ? total - state.Total[engine]
                        : 0;
                    percent = totalDelta == 0 ? 0 : delta * 100.0 / totalDelta;
                }
                else
                {
                    percent = delta * 100.0 / elapsedNs;
                }

                AddToCell(_usage.Device, engine, percent / _usage.Capacity[slot]);
            }

            state.Busy[engine] = busy;
            state.Total[engine] = total;
            state.Seen[engine] = true;
        }

        state.Timestamp = now;
        return hasPrevious;
    }

    private void AddToCell(int device, int engine, double percent)
    {
        for (var i = 0; i < _cellCount; i++)
        {
            if (_cellDevice[i] == device && _cellEngine[i] == engine)
            {
                _cellBusy[i] += percent;
                return;
            }
        }

        if (_cellCount == _cellDevice.Length)
        {
            Array.Resize(ref _cellDevice, _cellCount * 2);
            Array.Resize(ref _cellEngine, _cellCount * 2);
            Array.Resize(ref _cellBusy, _cellCount * 2);
        }

        _cellDevice[_cellCount] = device;
        _cellEngine[_cellCount] = engine;
        _cellBusy[_cellCount] = percent;
        _cellCount++;
    }

    /// <summary>A client as tracked between reads: per process instance (pid + epoch), device and client id.</summary>
    private readonly record struct ClientKey(int ProcessId, int Epoch, int Device, ulong ClientId);

    /// <summary>A client counted in one read, across processes.</summary>
    private readonly record struct SharedClient(int Device, ulong ClientId);

    /// <summary>The previous counter values of one client, indexed by engine.</summary>
    private sealed class ClientState
    {
        public long Timestamp;
        public uint Generation;
        public ulong[] Busy = new ulong[8];
        public ulong[] Total = new ulong[8];
        public bool[] Seen = new bool[8];

        public void EnsureCapacity(int engines)
        {
            if (Busy.Length < engines)
            {
                var size = Math.Max(engines, Busy.Length * 2);
                Array.Resize(ref Busy, size);
                Array.Resize(ref Total, size);
                Array.Resize(ref Seen, size);
            }
        }
    }
}
