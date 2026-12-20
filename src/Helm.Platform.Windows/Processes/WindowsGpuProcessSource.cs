using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Platform.Windows.Pdh;
using Helm.Platform.Windows.Providers;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Processes;

/// <summary>
/// Per-process GPU use from the WDDM performance counters, computed like Task Manager's GPU, GPU engine, dedicated
/// and shared GPU memory columns.
/// </summary>
/// <remarks>
/// <para>
/// <c>\GPU Engine(*)\Utilization Percentage</c> has one instance per process and engine
/// (<c>pid_1234_luid_0x…_0x…_phys_0_eng_3_engtype_Copy</c>). Per process, the values of each engine (LUID, physical
/// adapter, engine index) are summed (names are unique, so that is usually one instance), and the process's GPU is
/// its busiest engine on any GPU; the engine type of that engine, as the driver names it ("3D", "Copy",
/// "VideoDecode", "Compute_0"), becomes <see cref="ProcessMetrics.GpuEngine"/> (null while the process is idle).
/// <c>\GPU Process Memory(*)\Dedicated Usage</c> and <c>Shared Usage</c> (<c>pid_1234_luid_…_phys_0</c>) are summed
/// over adapters. A process without any instance has no GPU context: it is not listed (0 % and no memory).
/// </para>
/// <para>
/// Its own PDH query, separate from the <c>windows.gpu</c> sensor provider (a module the user may switch off): the
/// utilization is a rate over the time between two reads of this source, i.e. the process read interval. Instance
/// names are parsed through <see cref="EngineNameCache"/> (only names that changed since the previous read), engine
/// type strings are interned, and all scratch dictionaries keep their capacity, so a steady read allocates nothing.
/// </para>
/// <para>Thread-safety: read from the sampling thread; a lock guards against <see cref="Dispose"/> racing a read.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsGpuProcessSource : IProcessMetricSource, IDisposable
{
    private const string DedicatedPath = @"\GPU Process Memory(*)\Dedicated Usage";
    private const string SharedPath = @"\GPU Process Memory(*)\Shared Usage";

    private readonly Lock _lock = new();
    private readonly EngineNameCache _names = new();
    private readonly Dictionary<EngineKey, EngineLoad> _engines = [];
    private readonly Dictionary<int, Busiest> _busiest = [];
    private readonly List<string> _engineTypes = [];
    private PdhQuery? _query;
    private PdhCounter? _engineCounter;
    private PdhCounter? _dedicated;
    private PdhCounter? _shared;

    private WindowsGpuProcessSource(PdhQuery query, PdhCounter engines, PdhCounter? dedicated, PdhCounter? shared)
    {
        _query = query;
        _engineCounter = engines;
        _dedicated = dedicated;
        _shared = shared;
    }

    public ProcessFields Fields => ProcessFields.Gpu;

    /// <summary>Engine instance names parsed (not found unchanged in the cache) by the last read.</summary>
    internal int EngineNamesParsed => _names.ParsedInPass;

    /// <summary>Engine instances in the last read.</summary>
    internal int EngineInstances => _names.Count;

    /// <summary>Opens the counters; null with a reason when the GPU counters do not exist here.</summary>
    public static WindowsGpuProcessSource? TryCreate(out string? reason)
    {
        var query = PdhQuery.TryOpen();
        if (query is null)
        {
            reason = "Per-process GPU use is not available: PDH could not be opened.";
            return null;
        }

        var engines = query.TryAddCounter(GpuProvider.EnginePath);
        if (engines is null)
        {
            query.Dispose();
            reason = "Per-process GPU use is not available: the 'GPU Engine' performance counters are missing (needs WDDM 2.4+).";
            return null;
        }

        var dedicated = query.TryAddCounter(DedicatedPath);
        var shared = query.TryAddCounter(SharedPath);
        reason = dedicated is null && shared is null
            ? "Per-process GPU memory is not available: the 'GPU Process Memory' performance counters are missing."
            : null;

        // The first collection only primes the rate; the first Read then reports the time since now.
        _ = query.Collect();
        return new WindowsGpuProcessSource(query, engines, dedicated, shared);
    }

    public bool Read(Dictionary<int, ProcessMetrics> metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        metrics.Clear();
        lock (_lock)
        {
            if (_query is null)
            {
                return false;
            }

            if (!_query.Collect(out var status))
            {
                // No instance at all (no process has a GPU context): nobody uses a GPU, which is a valid reading.
                return status == PdhNoData;
            }

            var enginesRead = ReadEngines(metrics);
            ReadMemory(_dedicated, metrics, dedicated: true, enginesRead);
            ReadMemory(_shared, metrics, dedicated: false, enginesRead);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _query?.Dispose();
            _query = null;
            _engineCounter = null;
            _dedicated = null;
            _shared = null;
        }
    }

    /// <returns>Whether the engine array was readable (so a process without engine instances is idle, not unknown).</returns>
    private bool ReadEngines(Dictionary<int, ProcessMetrics> metrics)
    {
        if (_engineCounter is null || !_engineCounter.TryGetArray(out var items))
        {
            _names.EndPass(0);
            return false;
        }

        _engines.Clear();
        _busiest.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            if (!_names.TryParse(i, items.GetName(i), out var instance, out var processId) || processId < 0 ||
                !items.TryGetValue(i, out var value) || !double.IsFinite(value))
            {
                continue;
            }

            var key = new EngineKey(processId, instance.Luid, instance.Physical, instance.Engine);
            ref var load = ref CollectionsMarshal.GetValueRefOrAddDefault(_engines, key, out var exists);
            if (!exists)
            {
                load.FirstIndex = i;
            }

            load.Sum += value;
        }

        _names.EndPass(items.Count);

        foreach (var (key, load) in _engines)
        {
            // Rounding can push one engine's per-process sum slightly over 100 %.
            var percent = Math.Clamp(load.Sum, 0, 100);
            ref var busiest = ref CollectionsMarshal.GetValueRefOrAddDefault(_busiest, key.ProcessId, out var exists);
            if (!exists || percent > busiest.Percent)
            {
                busiest = new Busiest(percent, load.FirstIndex);
            }
        }

        foreach (var (processId, busiest) in _busiest)
        {
            ref var entry = ref Entry(metrics, processId, enginesRead: true);
            entry.GpuPercent = busiest.Percent;
            entry.GpuEngine = busiest.Percent > 0 ? Intern(GpuInstanceNames.EngineTypeName(items.GetName(busiest.Index))) : null;
        }

        return true;
    }

    private static void ReadMemory(PdhCounter? counter, Dictionary<int, ProcessMetrics> metrics, bool dedicated,
        bool enginesRead)
    {
        if (counter is null || !counter.TryGetArray(out var items))
        {
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (!GpuInstanceNames.TryParseProcessId(items.GetName(i), out var processId) ||
                !items.TryGetValue(i, out var bytes) || !double.IsFinite(bytes) || bytes < 0)
            {
                continue;
            }

            ref var entry = ref Entry(metrics, processId, enginesRead);
            if (dedicated)
            {
                entry.GpuDedicatedBytes += (ulong)bytes;
            }
            else
            {
                entry.GpuSharedBytes += (ulong)bytes;
            }
        }
    }

    private static ref ProcessMetrics Entry(Dictionary<int, ProcessMetrics> metrics, int processId, bool enginesRead)
    {
        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(metrics, processId, out var exists);
        if (!exists)
        {
            // Listed only by the memory counters: idle when the engine counters were read, unknown otherwise.
            entry.GpuPercent = enginesRead ? 0 : double.NaN;
        }

        return ref entry;
    }

    /// <summary>One string per distinct engine type name; a handful exist per machine.</summary>
    private string? Intern(ReadOnlySpan<char> engineType)
    {
        if (engineType.IsEmpty)
        {
            return null;
        }

        foreach (var known in _engineTypes)
        {
            if (engineType.SequenceEqual(known))
            {
                return known;
            }
        }

        var text = engineType.ToString();
        _engineTypes.Add(text);
        return text;
    }

    private readonly record struct EngineKey(int ProcessId, ulong Luid, int Physical, int Engine);

    private struct EngineLoad
    {
        public double Sum;

        /// <summary>Index of the first instance of this engine in the current array (for its engine type name).</summary>
        public int FirstIndex;
    }

    private readonly record struct Busiest(double Percent, int Index);
}
