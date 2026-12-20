using System.Runtime.Versioning;
using Helm.Core.Sensors;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers.D3dkmt;

/// <summary>
/// GPU temperature, fan speed, memory and engine clock and engine voltage for every WDDM 2.4+ GPU, from the kernel
/// graphics stack's adapter performance data (<c>KMTQAITYPE_ADAPTERPERFDATA</c>, <c>KMTQAITYPE_NODEPERFDATA</c>). Vendor
/// neutral, no driver SDK, no elevation.
/// </summary>
/// <remarks>
/// <para>
/// Component ids come from <see cref="GpuAdapters"/> exactly as for <see cref="GpuProvider"/> (PCI address, else the PnP
/// instance path), so these sensors land on the same GPU component as the D3D engine counters and NVML. The provider
/// only declares references; keys start with <c>d3d/</c> because NVML declares <c>temperature</c>, <c>clock</c>, … on
/// the same component. Where both exist the sampler keeps NVML's roles (vendor providers come first); on GPUs without
/// a vendor provider (the AMD iGPU here) these are the primary temperature and clock.
/// </para>
/// <para>
/// The engine clock and voltage are read from node 0, which is the 3D engine on the drivers checked (NVIDIA 591.86:
/// 210 MHz idle, equal to NVML's graphics clock; AMD 32.0.21043: every node reports the same clock).
/// </para>
/// <para>
/// Presence: adapter handles stay open between samples. Every 10 s of sampler time the adapter LUIDs are compared with
/// the ones seen at discovery (allocation-free), so an added or removed GPU or a driver restart (new LUID) is a
/// topology change (~10 µs). The provider holds no delta state.
/// </para>
/// <para>
/// Cost (development machine): the adapter performance data is ~0.5 µs per GPU, but the node performance data costs
/// 0.4 ms (AMD) to 1 ms (NVIDIA) per query, so engine clock and voltage are <see cref="SensorCost.High"/> (on demand).
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class GpuPerfDataProvider : ISensorProvider
{
    private static readonly TimeSpan PresenceCheckInterval = TimeSpan.FromSeconds(10);

    private Adapter[] _adapters = [];
    private ulong[] _knownLuids = [];
    private D3dkmtAdapterInfo[] _enumeration = [];
    private ulong[] _enumeratedLuids = [];
    private TimeSpan _sincePresenceCheck;

    public string Name => "windows.gpu.sensors";

    public TimeSpan MinimumInterval => TimeSpan.FromSeconds(2);

    /// <summary>
    /// Why this provider cannot work here, or null when it can. Registered without a reporting GPU too: an eGPU or a
    /// driver install can add one later.
    /// </summary>
    public static string? Probe() => GpuAdapters.Enumerate().Count == 0
        ? "windows.gpu.sensors: D3DKMTEnumAdapters2 lists no display adapters."
        : null;

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        Close();

        var infos = GpuAdapters.Enumerate();
        _knownLuids = new ulong[infos.Count];
        for (var i = 0; i < infos.Count; i++)
        {
            _knownLuids[i] = infos[i].Luid;
        }

        // Headroom so that an added adapter is still enumerated (and seen as new) by the presence check.
        _enumeration = new D3dkmtAdapterInfo[infos.Count + 8];
        _enumeratedLuids = new ulong[_enumeration.Length];
        _sincePresenceCheck = TimeSpan.Zero;

        var adapters = new List<Adapter>();
        var deviceIdIds = new ComponentIdSet();
        var claimed = new HashSet<ComponentId>();
        foreach (var info in infos)
        {
            if (!info.IsHardware)
            {
                continue;
            }

            var adapter = TryOpen(info, registrar);
            if (adapter is null)
            {
                continue;
            }

            // Same id rules as GpuProvider: device-id based ids get a suffix per identical card, and a second adapter
            // object of one physical GPU (the RTX 4090 appears under two LUIDs on some systems) is left out.
            var id = info.IdKind == GpuIdKind.DeviceIds ? deviceIdIds.Claim(info.ComponentId) : info.ComponentId;
            if (!claimed.Add(id))
            {
                registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) is a second adapter object of {id}; " +
                    "only the first is shown.");
                adapter.Dispose();
                continue;
            }

            Declare(registrar, adapter, id);
            adapters.Add(adapter);
        }

        _adapters = [.. adapters];
        if (_adapters.Length == 0)
        {
            registrar.AddDiagnostic("No GPU reports temperature, fan or clocks through D3DKMT; checked again every 10 s.");
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        _sincePresenceCheck += context.Elapsed;
        if (_sincePresenceCheck >= PresenceCheckInterval)
        {
            _sincePresenceCheck = TimeSpan.Zero;
            if (!AdaptersUnchanged())
            {
                return SampleStatus.TopologyChanged;
            }
        }

        var anyRead = false;
        foreach (var adapter in _adapters)
        {
            anyRead |= adapter.Write(writer);
        }

        return anyRead || _adapters.Length == 0 ? SampleStatus.Ok : SampleStatus.Failed;
    }

    public void Dispose() => Close();

    /// <summary>Opens the adapter and reads what it reports; null (with a diagnostic) when it reports nothing usable.</summary>
    private static Adapter? TryOpen(GpuAdapterInfo info, ISensorRegistrar registrar)
    {
        var open = new D3dkmtOpenAdapterFromLuid
        {
            LuidLowPart = (uint)info.Luid,
            LuidHighPart = (int)(info.Luid >> 32),
        };
        if (D3DKMTOpenAdapterFromLuid(&open) < 0)
        {
            registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) could not be opened (D3DKMTOpenAdapterFromLuid).");
            return null;
        }

        var adapter = new Adapter(info, open.Adapter);
        D3dkmtAdapterPerfData perf = default;
        if (!adapter.TryQuery(KmtqaiAdapterPerfData, &perf, (uint)sizeof(D3dkmtAdapterPerfData)))
        {
            registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) reports no adapter performance data " +
                "(needs a WDDM 2.4+ driver that implements it).");
            adapter.Dispose();
            return null;
        }

        D3dkmtAdapterPerfDataCaps caps = default;
        var hasCaps = adapter.TryQuery(KmtqaiAdapterPerfDataCaps, &caps, (uint)sizeof(D3dkmtAdapterPerfDataCaps));
        D3dkmtNodePerfData node = default;
        var hasNode = adapter.TryQuery(KmtqaiNodePerfData, &node, (uint)sizeof(D3dkmtNodePerfData));

        adapter.Supported = GpuPerfMath.Supported(perf, hasCaps ? caps : null, hasNode ? node : null);
        if (adapter.Supported == GpuPerfSensors.None)
        {
            registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) reports no temperature, fan or clocks.");
            adapter.Dispose();
            return null;
        }

        if ((adapter.Supported & GpuPerfSensors.Temperature) == 0)
        {
            registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) reports no temperature.");
        }

        if (perf.Power > 0)
        {
            registrar.AddDiagnostic($"GPU '{info.Name}' ({info.LuidText}) reports power only as a share of an " +
                "unspecified limit; not shown.");
        }

        return adapter;
    }

    private static void Declare(ISensorRegistrar registrar, Adapter adapter, ComponentId id)
    {
        var info = adapter.Info;
        var properties = new Dictionary<string, string> { [ComponentProperties.Model] = info.Name };
        if (info.Address is { } address)
        {
            properties[ComponentProperties.PciAddress] = address.ToString();
        }

        if (info.VendorName is { } vendor)
        {
            properties[ComponentProperties.Vendor] = vendor;
        }

        // Only attaches sensors: GpuProvider and NVML describe the GPU; their declarations win in any order.
        registrar.AddComponent(new ComponentInfo(id, ComponentKind.Gpu, info.Name, ComponentIds.System, properties)
        {
            IsReference = true,
        });

        var supported = adapter.Supported;
        if ((supported & GpuPerfSensors.Temperature) != 0)
        {
            adapter.Temperature = registrar.AddSensor(new SensorInfo(id, "d3d/temperature", "D3D temperature",
                SensorKind.Temperature, SensorRole.GpuTemperature));
        }

        if ((supported & GpuPerfSensors.Fan) != 0)
        {
            adapter.Fan = registrar.AddSensor(new SensorInfo(id, "d3d/fan", "D3D fan", SensorKind.FanSpeed,
                SensorRole.GpuFanSpeed));
        }

        if ((supported & GpuPerfSensors.EngineClock) != 0)
        {
            adapter.EngineClock = registrar.AddSensor(new SensorInfo(id, "d3d/clock", "D3D engine clock",
                SensorKind.Clock, SensorRole.GpuCoreClock, SensorCost.High));
        }

        if ((supported & GpuPerfSensors.MemoryClock) != 0)
        {
            adapter.MemoryClock = registrar.AddSensor(new SensorInfo(id, "d3d/memory-clock", "D3D memory clock",
                SensorKind.Clock));
        }

        if ((supported & GpuPerfSensors.EngineVoltage) != 0)
        {
            adapter.EngineVoltage = registrar.AddSensor(new SensorInfo(id, "d3d/voltage", "D3D engine voltage",
                SensorKind.Voltage, SensorRole.None, SensorCost.High));
        }
    }

    /// <summary>Whether the enumerated adapter LUIDs are still exactly those seen at discovery.</summary>
    private bool AdaptersUnchanged()
    {
        var count = GpuAdapters.EnumerateLuids(_enumeration, _enumeratedLuids);
        if (count != _knownLuids.Length)
        {
            return false;
        }

        var known = _knownLuids.AsSpan();
        foreach (var luid in _enumeratedLuids.AsSpan(0, count))
        {
            if (!known.Contains(luid))
            {
                return false;
            }
        }

        return true;
    }

    private void Close()
    {
        foreach (var adapter in _adapters)
        {
            adapter.Dispose();
        }

        _adapters = [];
    }

    /// <summary>An open adapter handle and its sensor handles.</summary>
    private sealed class Adapter(GpuAdapterInfo info, uint handle) : IDisposable
    {
        private uint _handle = handle;

        public GpuAdapterInfo Info { get; } = info;
        public GpuPerfSensors Supported { get; set; }
        public SensorHandle Temperature { get; set; }
        public SensorHandle Fan { get; set; }
        public SensorHandle EngineClock { get; set; }
        public SensorHandle MemoryClock { get; set; }
        public SensorHandle EngineVoltage { get; set; }

        /// <summary>Writes the declared values; false when the adapter did not answer. Allocates nothing.</summary>
        public bool Write(SensorWriter writer)
        {
            D3dkmtAdapterPerfData perf = default;
            if (!TryQuery(KmtqaiAdapterPerfData, &perf, (uint)sizeof(D3dkmtAdapterPerfData)))
            {
                return false;
            }

            if (Temperature.IsValid)
            {
                writer.Set(Temperature, GpuPerfMath.ToCelsius(perf.Temperature));
            }

            if (Fan.IsValid)
            {
                writer.Set(Fan, perf.FanRpm);
            }

            if (MemoryClock.IsValid)
            {
                writer.Set(MemoryClock, perf.MemoryFrequency);
            }

            var clockActive = EngineClock.IsValid && writer.IsActive(EngineClock);
            var voltageActive = EngineVoltage.IsValid && writer.IsActive(EngineVoltage);
            if (clockActive || voltageActive)
            {
                D3dkmtNodePerfData node = default;
                if (TryQuery(KmtqaiNodePerfData, &node, (uint)sizeof(D3dkmtNodePerfData)))
                {
                    if (clockActive)
                    {
                        writer.Set(EngineClock, node.Frequency);
                    }

                    if (voltageActive)
                    {
                        writer.Set(EngineVoltage, GpuPerfMath.ToVolts(node.Voltage));
                    }
                }
            }

            return true;
        }

        public bool TryQuery(int type, void* data, uint size)
        {
            var query = new D3dkmtQueryAdapterInfo
            {
                Adapter = _handle,
                Type = type,
                PrivateDriverData = data,
                PrivateDriverDataSize = size,
            };
            return D3DKMTQueryAdapterInfo(&query) >= 0;
        }

        public void Dispose()
        {
            if (_handle != 0)
            {
                var close = new D3dkmtCloseAdapter { Adapter = _handle };
                _ = D3DKMTCloseAdapter(&close);
                _handle = 0;
            }
        }
    }
}
