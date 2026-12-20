using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Pdh;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers;

/// <summary>
/// Vendor-neutral GPU load and memory from the WDDM performance counters, computed like Task Manager.
/// Adapters come from D3DKMT so they carry PCI addresses and merge with vendor providers (NVML) on one component.
/// </summary>
/// <remarks>
/// <para>
/// <c>\GPU Engine(*)\Utilization Percentage</c> has one instance per process and engine. Per engine the processes
/// are summed; an adapter's utilization is its busiest engine, and an engine class's utilization is its busiest
/// engine of that class. All sensor keys start with <c>d3d/</c> because vendor providers declare their own
/// <c>utilization</c>, <c>memory/used</c>, … on the same component.
/// </para>
/// <para>
/// Engine classes and engine indexes are learned from instance names. When a new class or a larger index shows up
/// (a process starts using the video encoder), the provider reports a topology change and declares it; what it has
/// learned is kept across discoveries, so this settles after the first occurrence.
/// </para>
/// <para>
/// Presence: every live adapter has a <c>\GPU Adapter Memory(*)</c> instance. A declared adapter without one (eGPU
/// unplugged, GPU disabled) is a topology change, and discovery leaves it out until its instance returns, so a removed
/// GPU shows "not available" instead of an idle 0 % and its memory size. Without the memory counters, the adapter list
/// is compared with <c>D3DKMTEnumAdapters2</c> every 10 s instead.
/// </para>
/// <para>
/// Topology changes keep the PDH query: its rate state and its latest collection survive discovery, and the sample
/// that follows a change in the same tick reuses that collection instead of collecting again (a second collection
/// microseconds later would turn every rate into noise).
/// </para>
/// <para>
/// Cost: ~1 ms per tick on the development machine (~900 engine instances), dominated by <c>PdhCollectQueryData</c>
/// (0.5-0.8 ms) and formatting the array. Instance names are compared with the previous collection's instead of parsed
/// again when they are unchanged (they mostly are). The provider is not throttled (<see cref="MinimumInterval"/> is zero)
/// because GPU load is a headline value; the cost grows with the number of processes that use a GPU.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class GpuProvider : ISensorProvider
{
    internal const string EnginePath = @"\GPU Engine(*)\Utilization Percentage";
    private const string DedicatedPath = @"\GPU Adapter Memory(*)\Dedicated Usage";
    private const string SharedPath = @"\GPU Adapter Memory(*)\Shared Usage";

    // Engines per physical adapter that are tracked without rediscovery; large iGPUs expose ~40.
    private const int MinimumEngineSlots = 64;
    private const byte NoEngine = byte.MaxValue;
    private const long EnumerationCheckMilliseconds = 10_000;

    private static readonly EngineSensor[] EngineSensors =
    [
        new(GpuEngineType.ThreeD, "d3d/engine/3d", "D3D 3D engine"),
        new(GpuEngineType.Copy, "d3d/engine/copy", "D3D copy engine"),
        new(GpuEngineType.VideoDecode, "d3d/engine/video-decode", "D3D video decode"),
        new(GpuEngineType.VideoEncode, "d3d/engine/video-encode", "D3D video encode"),
        new(GpuEngineType.Compute, "d3d/engine/compute", "D3D compute"),
    ];

    // Survive rediscovery: what each adapter has shown so far, and LUIDs that D3DKMT does not enumerate.
    private readonly Dictionary<ulong, AdapterHistory> _history = [];
    private readonly HashSet<ulong> _ignored = [];
    private readonly EngineNameCache _engineNames = new();

    private AdapterState[] _adapters = [];
    private PdhQuery? _query;
    private PdhCounter? _engines;
    private PdhCounter? _dedicated;
    private PdhCounter? _shared;
    private bool _collectFailed;

    // The tick whose data the counters hold, and whether the next sample may reuse it (after a topology change).
    private long _collectedAt;
    private bool _reuseCollection;

    // Presence check by enumeration, used only when the memory counters are missing.
    private D3dkmtAdapterInfo[] _enumeration = [];
    private ulong[] _enumeratedLuids = [];
    private long _nextEnumerationCheck;

    public string Name => "windows.gpu";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    /// <summary>Engine instance names parsed (not found unchanged in the cache) by the last sample.</summary>
    internal int EngineNamesParsed => _engineNames.ParsedInPass;

    /// <summary>Engine instances in the last collection.</summary>
    internal int EngineInstances => _engineNames.Count;

    /// <summary>
    /// Why this provider cannot work here, or null when it can. A machine without a hardware GPU yet still gets the
    /// provider: an eGPU or a driver install can add one later.
    /// </summary>
    public static string? Probe()
    {
        using var query = PdhQuery.TryOpen();
        return query?.TryAddCounter(EnginePath) is null
            ? "windows.gpu: the 'GPU Engine' performance counters are not available (needs WDDM 2.4+)."
            : null;
    }

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        if (_query is null || _collectFailed)
        {
            OpenQuery();
        }

        var infos = GpuAdapters.Enumerate();
        var adapters = new AdapterState[infos.Count];
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if (!_history.TryGetValue(info.Luid, out var history))
            {
                history = new AdapterHistory();
                _history.Add(info.Luid, history);
            }

            adapters[i] = new AdapterState(info, history);
        }

        _adapters = adapters;
        _enumeration = new D3dkmtAdapterInfo[infos.Count + 8];
        _enumeratedLuids = new ulong[_enumeration.Length];
        _nextEnumerationCheck = Environment.TickCount64 + EnumerationCheckMilliseconds;

        LearnEngines();
        var (dedicatedKnown, hasDedicated) = FindMemoryInstances(_dedicated);
        var (sharedKnown, hasShared) = FindMemoryInstances(_shared);
        var presenceKnown = dedicatedKnown || sharedKnown;
        if (!presenceKnown)
        {
            registrar.AddDiagnostic("The 'GPU Adapter Memory' counters are not available: no memory sensors, and removed " +
                "GPUs are detected by enumerating adapters every 10 s.");
        }

        var claimed = new HashSet<ComponentId>();
        var deviceIdIds = new ComponentIdSet();
        var hardware = 0;
        for (var i = 0; i < adapters.Length; i++)
        {
            var adapter = adapters[i];
            var info = adapter.Info;
            if (!info.IsHardware)
            {
                continue;
            }

            hardware++;
            if (presenceKnown && !hasDedicated[i] && !hasShared[i])
            {
                // Listed by D3DKMT but gone from the counters: being removed or disabled. Declared again when it returns.
                adapter.ExcludedAsAbsent = true;
                registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) has no performance counter instances " +
                    "(removed or disabled); it is shown again when they return.");
                continue;
            }

            if (adapter.History.Types == 0)
            {
                registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) has shown no engine activity yet; it is " +
                    "declared when a process uses it.");
                continue;
            }

            var id = info.IdKind == GpuIdKind.DeviceIds ? deviceIdIds.Claim(info.ComponentId) : info.ComponentId;
            if (!claimed.Add(id))
            {
                // One component per physical GPU: a second adapter object on the same device would collide.
                registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) is a second adapter object of {id}; " +
                    "only the first is shown.");
                continue;
            }

            if (info.IdKind == GpuIdKind.Luid)
            {
                registrar.AddDiagnostic($"GPU '{info.Name}' has no PCI address, device path or device ids; its id " +
                    $"{id} is based on the adapter LUID and changes after a restart.");
            }

            Declare(registrar, adapter, id, hasDedicated[i], hasShared[i]);
        }

        if (hardware == 0)
        {
            registrar.AddDiagnostic("No hardware display adapter found (D3DKMTEnumAdapters2); a GPU that appears later " +
                "is picked up from the performance counters.");
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        if (_query is null || _engines is null)
        {
            return SampleStatus.Failed;
        }

        // After a topology change the engine samples again in the same tick; the counters already hold this tick's data.
        var reuse = _reuseCollection && _collectedAt == context.Timestamp;
        _reuseCollection = false;
        if (!reuse)
        {
            if (!_query.Collect())
            {
                _collectFailed = true;
                return SampleStatus.Failed;
            }

            _collectFailed = false;
            _collectedAt = context.Timestamp;
        }

        foreach (var adapter in _adapters)
        {
            adapter.Reset();
        }

        var topologyChanged = false;
        var engineValues = AccumulateEngines(ref topologyChanged);
        var presenceKnown = AccumulateMemory(_dedicated, dedicated: true, ref topologyChanged);
        presenceKnown |= AccumulateMemory(_shared, dedicated: false, ref topologyChanged);
        if (presenceKnown)
        {
            foreach (var adapter in _adapters)
            {
                // Removed (declared, no instance) or back (left out as absent, instance again).
                topologyChanged |= adapter.Declared != adapter.Present && (adapter.Declared || adapter.ExcludedAsAbsent);
            }
        }
        else
        {
            topologyChanged |= !DeclaredAdaptersAreEnumerated();
        }

        if (topologyChanged)
        {
            // Nothing is written; the next sample in this tick reuses this collection (PDH's rate state advanced once).
            _reuseCollection = true;
            return SampleStatus.TopologyChanged;
        }

        // The first collection after discovery or idle only primes the rate; its values span an arbitrary interval.
        if (engineValues && !context.IsFirstSample)
        {
            foreach (var adapter in _adapters)
            {
                if (adapter.Declared)
                {
                    WriteEngines(writer, adapter);
                }
            }
        }

        foreach (var adapter in _adapters)
        {
            if (!adapter.Declared)
            {
                continue;
            }

            if (adapter.HasDedicatedUsed)
            {
                writer.Set(adapter.DedicatedUsed, adapter.DedicatedUsedBytes);
            }

            if (adapter.HasSharedUsed)
            {
                writer.Set(adapter.SharedUsed, adapter.SharedUsedBytes);
            }

            if (adapter.DedicatedTotal.IsValid)
            {
                writer.Set(adapter.DedicatedTotal, adapter.Info.DedicatedVideoMemory);
            }
        }

        return SampleStatus.Ok;
    }

    public void Dispose() => CloseQuery();

    private static void Declare(ISensorRegistrar registrar, AdapterState adapter, ComponentId id, bool hasDedicated,
        bool hasShared)
    {
        var info = adapter.Info;
        var properties = new Dictionary<string, string>
        {
            [ComponentProperties.Model] = info.Name,
            [ComponentProperties.DedicatedMemoryBytes] = ComponentProperties.FormatInteger(info.DedicatedVideoMemory),
            [ComponentProperties.SharedMemoryBytes] = ComponentProperties.FormatInteger(info.SharedSystemMemory),
            ["luid"] = info.LuidText,
        };
        if (info.VendorName is { } vendor)
        {
            properties[ComponentProperties.Vendor] = vendor;
        }

        if (info.Address is { } address)
        {
            properties[ComponentProperties.PciAddress] = address.ToString();
        }

        if (info.VendorId is > 0 and <= ushort.MaxValue && info.DeviceId <= ushort.MaxValue)
        {
            properties[ComponentProperties.PciVendorId] = ComponentProperties.FormatPciId((ushort)info.VendorId);
            properties[ComponentProperties.PciDeviceId] = ComponentProperties.FormatPciId((ushort)info.DeviceId);
        }

        if (info.DriverVersion is { } driver)
        {
            properties[ComponentProperties.Driver] = driver;
        }

        if (info.IdKind == GpuIdKind.DeviceInstance)
        {
            properties[ComponentProperties.Key] = info.DeviceInstancePath!;
        }

        registrar.AddComponent(new ComponentInfo(id, ComponentKind.Gpu, info.Name, ComponentIds.System, properties));

        adapter.Utilization = registrar.AddSensor(new SensorInfo(id, "d3d/utilization", "D3D utilization",
            SensorKind.Utilization, SensorRole.GpuUtilization, SensorCost.Medium));
        foreach (var engine in EngineSensors)
        {
            if ((adapter.History.Types & Bit(engine.Type)) != 0)
            {
                adapter.EngineHandles[(int)engine.Type] = registrar.AddSensor(new SensorInfo(id, engine.Key,
                    engine.Name, SensorKind.Utilization, SensorRole.None, SensorCost.Medium));
            }
        }

        if (hasDedicated)
        {
            adapter.DedicatedUsed = registrar.AddSensor(new SensorInfo(id, "d3d/memory/dedicated-used",
                "D3D dedicated memory used", SensorKind.Data, SensorRole.GpuMemoryUsed, SensorCost.Medium));
        }

        if (hasShared)
        {
            adapter.SharedUsed = registrar.AddSensor(new SensorInfo(id, "d3d/memory/shared-used",
                "D3D shared memory used", SensorKind.Data, SensorRole.None, SensorCost.Medium));
        }

        if (info.DedicatedVideoMemory > 0)
        {
            adapter.DedicatedTotal = registrar.AddSensor(new SensorInfo(id, "d3d/memory/dedicated-total",
                "D3D dedicated memory", SensorKind.Data, SensorRole.GpuMemoryTotal));
        }

        adapter.Allocate();
        adapter.DeclaredTypes = adapter.History.Types;
        adapter.Declared = true;
    }

    private void OpenQuery()
    {
        CloseQuery();
        _query = PdhQuery.TryOpen() ?? throw new InvalidOperationException("PDH is not available.");
        _engines = _query.TryAddCounter(EnginePath) ??
            throw new InvalidOperationException("The 'GPU Engine' performance counters are not available.");
        _dedicated = _query.TryAddCounter(DedicatedPath);
        _shared = _query.TryAddCounter(SharedPath);

        // PDH cannot format a rate counter until it has two collections, and without a formatted array there are no
        // instance names to learn engines from. The values of this pair span microseconds and are never written.
        _ = _query.Collect();
        _collectFailed = !_query.Collect();
        _reuseCollection = false;
    }

    /// <summary>Records engine classes and index ranges from the current instance names (discovery only).</summary>
    private void LearnEngines()
    {
        if (_engines is null || !_engines.TryGetArray(out var items))
        {
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (!GpuInstanceNames.TryParseEngine(items.GetName(i), out var instance))
            {
                continue;
            }

            if (Find(instance.Luid) is { } adapter)
            {
                _ = adapter.History.Observe(instance);
            }
            else
            {
                _ignored.Add(instance.Luid);
            }
        }
    }

    /// <returns>Whether the counter had instances, and which adapters have one.</returns>
    private (bool Known, bool[] Found) FindMemoryInstances(PdhCounter? counter)
    {
        var found = new bool[_adapters.Length];
        if (counter is null || !counter.TryGetArray(out var items) || items.Count == 0)
        {
            return (false, found);
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (GpuInstanceNames.TryParseAdapter(items.GetName(i), out var luid, out _))
            {
                var index = IndexOf(luid);
                if (index >= 0)
                {
                    found[index] = true;
                }
            }
        }

        return (true, found);
    }

    /// <returns>True when at least one engine value was valid.</returns>
    private bool AccumulateEngines(ref bool topologyChanged)
    {
        if (!_engines!.TryGetArray(out var items))
        {
            _engineNames.EndPass(0);
            return false;
        }

        var anyValid = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (!_engineNames.TryParse(i, items.GetName(i), out var instance))
            {
                continue;
            }

            var adapter = Find(instance.Luid);
            if (adapter is null)
            {
                // A LUID D3DKMT did not list at discovery: maybe a new adapter. Rediscover once to find out.
                topologyChanged |= _ignored.Add(instance.Luid);
                continue;
            }

            if (!adapter.Info.IsHardware || adapter.ExcludedAsAbsent)
            {
                continue;
            }

            if (!adapter.Declared || !adapter.Fits(instance) || (adapter.DeclaredTypes & Bit(instance.Type)) == 0)
            {
                // Only news is a topology change; an adapter left out on purpose (duplicate id) must not loop.
                topologyChanged |= adapter.History.Observe(instance);
                continue;
            }

            if (items.TryGetValue(i, out var value) && double.IsFinite(value))
            {
                adapter.Add(instance, value);
                anyValid = true;
            }
        }

        _engineNames.EndPass(items.Count);
        return anyValid;
    }

    private static void WriteEngines(SensorWriter writer, AdapterState adapter)
    {
        Span<double> byType = stackalloc double[EngineSensors.Length + 1];
        byType.Clear();
        double busiest = 0;
        var sums = adapter.Sums;
        var types = adapter.Types;
        for (var slot = 0; slot < sums.Length; slot++)
        {
            if (types[slot] == NoEngine)
            {
                continue;
            }

            // Per-process shares of one engine can add up to slightly more than 100 % from rounding.
            var load = Math.Clamp(sums[slot], 0, 100);
            busiest = Math.Max(busiest, load);
            byType[types[slot]] = Math.Max(byType[types[slot]], load);
        }

        // No instance of an engine of a present adapter means no process has work queued on it: idle, not unknown.
        writer.Set(adapter.Utilization, busiest);
        foreach (var engine in EngineSensors)
        {
            var handle = adapter.EngineHandles[(int)engine.Type];
            if (handle.IsValid)
            {
                writer.Set(handle, byType[(int)engine.Type]);
            }
        }
    }

    /// <summary>Sums memory usage per declared adapter and marks every adapter that has an instance as present.</summary>
    /// <returns>Whether the counter had instances, so presence is known.</returns>
    private bool AccumulateMemory(PdhCounter? counter, bool dedicated, ref bool topologyChanged)
    {
        if (counter is null || !counter.TryGetArray(out var items) || items.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (!GpuInstanceNames.TryParseAdapter(items.GetName(i), out var luid, out _))
            {
                continue;
            }

            if (Find(luid) is not { } adapter)
            {
                topologyChanged |= _ignored.Add(luid);
                continue;
            }

            adapter.Present = true;
            if (!adapter.Declared || !items.TryGetValue(i, out var bytes) || !double.IsFinite(bytes) || bytes < 0)
            {
                continue;
            }

            // Linked adapters report one instance per physical adapter; the logical adapter uses them all.
            if (dedicated)
            {
                adapter.DedicatedUsedBytes += bytes;
                adapter.HasDedicatedUsed = adapter.DedicatedUsed.IsValid;
            }
            else
            {
                adapter.SharedUsedBytes += bytes;
                adapter.HasSharedUsed = adapter.SharedUsed.IsValid;
            }
        }

        return true;
    }

    /// <summary>
    /// Fallback presence check without memory counters: at most every 10 s, every declared adapter must still be
    /// enumerated and no unknown adapter may have appeared.
    /// </summary>
    private bool DeclaredAdaptersAreEnumerated()
    {
        var now = Environment.TickCount64;
        if (now < _nextEnumerationCheck)
        {
            return true;
        }

        _nextEnumerationCheck = now + EnumerationCheckMilliseconds;
        var count = GpuAdapters.EnumerateLuids(_enumeration, _enumeratedLuids);
        if (count < 0)
        {
            return false;
        }

        var luids = _enumeratedLuids.AsSpan(0, count);
        foreach (var adapter in _adapters)
        {
            if (adapter.Declared && !luids.Contains(adapter.Info.Luid))
            {
                return false;
            }
        }

        foreach (var luid in luids)
        {
            if (IndexOf(luid) < 0 && _ignored.Add(luid))
            {
                return false;
            }
        }

        return true;
    }

    private AdapterState? Find(ulong luid)
    {
        var index = IndexOf(luid);
        return index < 0 ? null : _adapters[index];
    }

    private int IndexOf(ulong luid)
    {
        var adapters = _adapters;
        for (var i = 0; i < adapters.Length; i++)
        {
            if (adapters[i].Info.Luid == luid)
            {
                return i;
            }
        }

        return -1;
    }

    private void CloseQuery()
    {
        _query?.Dispose();
        _query = null;
        _engines = null;
        _dedicated = null;
        _shared = null;
        _reuseCollection = false;
    }

    private static uint Bit(GpuEngineType type) => 1u << (int)type;

    private readonly record struct EngineSensor(GpuEngineType Type, string Key, string Name);

    /// <summary>What an adapter has shown in its instance names so far.</summary>
    private sealed class AdapterHistory
    {
        public uint Types { get; private set; }
        public int MaxPhysical { get; private set; }
        public int MaxEngine { get; private set; }

        /// <returns>True when the instance showed something new.</returns>
        public bool Observe(in GpuEngineInstance instance)
        {
            var types = Types | Bit(instance.Type);
            var maxPhysical = Math.Max(MaxPhysical, instance.Physical);
            var maxEngine = Math.Max(MaxEngine, instance.Engine);
            var changed = types != Types || maxPhysical != MaxPhysical || maxEngine != MaxEngine;
            Types = types;
            MaxPhysical = maxPhysical;
            MaxEngine = maxEngine;
            return changed;
        }
    }

    private sealed class AdapterState(GpuAdapterInfo info, AdapterHistory history)
    {
        private int _enginesPerPhysical;
        private int _physicalCount;

        public GpuAdapterInfo Info { get; } = info;
        public AdapterHistory History { get; } = history;
        public bool Declared { get; set; }
        public uint DeclaredTypes { get; set; }

        /// <summary>Left out at discovery because it had no counter instances (being removed or disabled).</summary>
        public bool ExcludedAsAbsent { get; set; }

        /// <summary>Has a <c>GPU Adapter Memory</c> instance in the current collection.</summary>
        public bool Present { get; set; }

        /// <summary>Summed process load per engine slot (<c>physical * engines + engine</c>).</summary>
        public double[] Sums { get; private set; } = [];

        /// <summary>Engine class per slot, or <see cref="NoEngine"/> when the slot had no valid instance.</summary>
        public byte[] Types { get; private set; } = [];

        public SensorHandle Utilization { get; set; }
        public SensorHandle[] EngineHandles { get; } = new SensorHandle[EngineSensors.Length + 1];
        public SensorHandle DedicatedUsed { get; set; }
        public SensorHandle SharedUsed { get; set; }
        public SensorHandle DedicatedTotal { get; set; }

        public double DedicatedUsedBytes { get; set; }
        public double SharedUsedBytes { get; set; }
        public bool HasDedicatedUsed { get; set; }
        public bool HasSharedUsed { get; set; }

        public void Allocate()
        {
            // Sized from the history at declaration; the history may grow later, these sizes do not.
            _enginesPerPhysical = Math.Max(MinimumEngineSlots, History.MaxEngine + 1);
            _physicalCount = History.MaxPhysical + 1;
            var slots = _physicalCount * _enginesPerPhysical;
            Sums = new double[slots];
            Types = new byte[slots];
            Types.AsSpan().Fill(NoEngine);
        }

        public bool Fits(in GpuEngineInstance instance) =>
            (uint)instance.Engine < (uint)_enginesPerPhysical && (uint)instance.Physical < (uint)_physicalCount;

        public void Add(in GpuEngineInstance instance, double value)
        {
            var slot = (instance.Physical * _enginesPerPhysical) + instance.Engine;
            Sums[slot] += value;
            Types[slot] = (byte)instance.Type;
        }

        public void Reset()
        {
            Sums.AsSpan().Clear();
            Types.AsSpan().Fill(NoEngine);
            DedicatedUsedBytes = 0;
            SharedUsedBytes = 0;
            HasDedicatedUsed = false;
            HasSharedUsed = false;
            Present = false;
        }
    }
}
