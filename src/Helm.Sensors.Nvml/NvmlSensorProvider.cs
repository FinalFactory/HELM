using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Sensors;

namespace Helm.Sensors.Nvml;

/// <summary>Which NVML sensors a provider instance reads. Split by cost so slow reads get their own interval.</summary>
internal enum NvmlSensorSet : byte
{
    /// <summary>
    /// Cheap reads (driver-cached, about 150 µs per GPU together): load, memory, temperature, power, clocks, video.
    /// </summary>
    Fast,

    /// <summary>
    /// Reads that go to the board and cost real time: fan (~0.6 ms per call on an RTX 4090, driver 591.86) and the
    /// energy counter (~1.5 ms). Sampled every <see cref="NvmlSensorProvider.SlowInterval"/>; energy only on demand.
    /// </summary>
    Slow,
}

/// <summary>Knobs of <see cref="NvmlSensorProvider"/>; tests replace the defaults.</summary>
/// <param name="TopologyCheckInterval">
/// How often <c>nvmlDeviceGetCount_v2</c> checks for added or removed GPUs. GPUs rarely come and go (eGPU, driver
/// reload), so this is throttled instead of costing a call every tick.
/// </param>
/// <param name="OpenPowerState">Opens the runtime power-state probe of a GPU, or returns null.</param>
internal sealed record NvmlProviderOptions(TimeSpan TopologyCheckInterval,
    Func<PciAddress, IGpuPowerState?> OpenPowerState)
{
    public static NvmlProviderOptions Default { get; } = new(TimeSpan.FromSeconds(5), GpuPowerStates.Open);
}

/// <summary>
/// NVIDIA GPU sensors through NVML: load, memory, temperature, power, clocks, video engines, fan and energy.
/// GPUs are keyed by PCI address, so OS counters for the same GPU (for example the Windows PDH provider's
/// <c>d3d/…</c> sensors) land on the same component.
/// </summary>
/// <remarks>
/// Every sensor is probed once in <see cref="Discover"/> and declared only if NVML answered it successfully, so a
/// GPU or driver without, say, fan control simply has no fan sensor. <see cref="Sample"/> makes one NVML call per
/// sensor group and allocates nothing. Two instances run side by side, one per <see cref="NvmlSensorSet"/>; each
/// holds its own NVML reference (<c>nvmlInit</c> is reference-counted).
/// <para>
/// Runtime power: NVML queries resume a runtime-suspended GPU (an idle Optimus/PRIME laptop dGPU in D3), which would
/// keep it powered. Where the OS tells the power state without waking the device (<see cref="GpuPowerStates"/>;
/// Linux today), a suspended GPU is skipped: no NVML call, its values are unavailable. A GPU that is suspended at
/// discovery is declared without sensors; when something else wakes it, the provider reports
/// <see cref="SampleStatus.TopologyChanged"/> and probes it then. <c>nvmlInit</c> and the PCI info lookup still run
/// once per discovery; whether those touch a suspended GPU could not be checked on the development machine.
/// </para>
/// <para>
/// NVML keeps no counter state here (energy is published raw), so <see cref="SampleStatus.TopologyChanged"/> loses
/// nothing; the provider returns it before reading anything once it knows the GPU set changed.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
internal sealed unsafe class NvmlSensorProvider : ISensorProvider
{
    /// <summary>Interval of the <see cref="NvmlSensorSet.Slow"/> provider.</summary>
    public static readonly TimeSpan SlowInterval = TimeSpan.FromSeconds(5);

    private readonly NvmlApi _api;
    private readonly NvmlSensorSet _set;
    private readonly NvmlProviderOptions _options;
    private Device[] _devices = [];
    private uint _deviceCount;
    private long _nextTopologyCheck;
    private bool _disposed;

    private NvmlSensorProvider(NvmlApi api, NvmlSensorSet set, NvmlProviderOptions options)
    {
        _api = api;
        _set = set;
        _options = options;
    }

    public string Name => _set == NvmlSensorSet.Fast ? "nvml" : "nvml.slow";

    public TimeSpan MinimumInterval => _set == NvmlSensorSet.Fast ? TimeSpan.Zero : SlowInterval;

    /// <summary>
    /// Initializes NVML (<c>nvmlInit_v2</c>, reference-counted by NVML) and returns a provider that owns one
    /// reference, or null with NVML's error text when initialization fails (driver not loaded, no permission, …).
    /// </summary>
    /// <remarks>
    /// The provider is returned even when NVML sees no GPU yet: it checks again every
    /// <see cref="NvmlProviderOptions.TopologyCheckInterval"/> and reports <see cref="SampleStatus.TopologyChanged"/>
    /// when one appears (eGPU, driver reload).
    /// </remarks>
    public static NvmlSensorProvider? TryCreate(NvmlApi api, NvmlSensorSet set, out string? error,
        NvmlProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        var result = api.InitV2();
        if (result != NvmlReturn.Success)
        {
            error = api.Describe(result);
            return null;
        }

        error = null;
        return new NvmlSensorProvider(api, set, options ?? NvmlProviderOptions.Default);
    }

    public void Discover(ISensorRegistrar registrar)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(registrar);
        DisposePowerStates();
        _devices = [];

        uint count;
        var result = _api.DeviceGetCountV2(&count);
        if (result != NvmlReturn.Success)
        {
            throw new InvalidOperationException("nvmlDeviceGetCount_v2 failed: " + _api.Describe(result));
        }

        var driver = ReadDriverVersion();
        var devices = new List<Device>((int)count);
        try
        {
            DiscoverDevices(registrar, count, driver, devices);
        }
        catch
        {
            foreach (var device in devices)
            {
                device.PowerState?.Dispose();
            }

            throw;
        }

        if (count == 0 && _set == NvmlSensorSet.Fast)
        {
            registrar.AddDiagnostic(string.Create(CultureInfo.InvariantCulture,
                $"NVML reports no GPU; checking again every {_options.TopologyCheckInterval.TotalSeconds:0.#} s."));
        }

        _devices = [.. devices];
        _deviceCount = count;
        ScheduleTopologyCheck();
    }

    private void DiscoverDevices(ISensorRegistrar registrar, uint count, string? driver, List<Device> devices)
    {
        var seen = new HashSet<ComponentId>();
        for (var index = 0u; index < count; index++)
        {
            nint handle;
            // A GPU the process may not open (Linux cgroups, NO_PERMISSION) is skipped; the others still work.
            var handleResult = _api.DeviceGetHandleByIndexV2(index, &handle);
            if (handleResult != NvmlReturn.Success)
            {
                registrar.AddDiagnostic(string.Create(CultureInfo.InvariantCulture,
                    $"NVML GPU {index} cannot be opened: {_api.Describe(handleResult)}"));
                continue;
            }

            var device = DiscoverDevice(registrar, index, handle, driver, seen);
            if (device.HasSensors || device.WaitsForWake)
            {
                devices.Add(device);
            }
            else
            {
                device.PowerState?.Dispose();
            }
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // The GPU set is checked first, so a change is reported before anything is read.
        var countFailed = false;
        if (Stopwatch.GetTimestamp() >= _nextTopologyCheck)
        {
            ScheduleTopologyCheck();
            uint count;
            var countResult = _api.DeviceGetCountV2(&count);
            if (countResult == NvmlReturn.GpuIsLost || (countResult == NvmlReturn.Success && count != _deviceCount))
            {
                return SampleStatus.TopologyChanged;
            }

            countFailed = countResult != NvmlReturn.Success;
        }

        var tally = default(Tally);
        for (var i = 0; i < _devices.Length; i++)
        {
            ref var device = ref _devices[i];
            if (device.PowerState is { } power && power.IsSuspended())
            {
                continue; // Asleep: any NVML call would wake it. Its values stay unavailable.
            }

            if (device.WaitsForWake)
            {
                return SampleStatus.TopologyChanged; // Woke up: probe its sensors now.
            }

            SampleDevice(writer, ref device, ref tally);
            if (tally.Lost)
            {
                return SampleStatus.TopologyChanged;
            }
        }

        if (tally.Succeeded == 0 && (tally.Failed > 0 || countFailed))
        {
            return SampleStatus.Failed;
        }

        return SampleStatus.Ok;
    }

    /// <summary>Releases this provider's NVML reference (<c>nvmlShutdown</c>) once.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposePowerStates();
        _devices = [];
        _ = _api.Shutdown();
    }

    private void ScheduleTopologyCheck() => _nextTopologyCheck = Stopwatch.GetTimestamp() +
        (long)(_options.TopologyCheckInterval.TotalSeconds * Stopwatch.Frequency);

    private void DisposePowerStates()
    {
        foreach (var device in _devices)
        {
            device.PowerState?.Dispose();
        }
    }

    private void SampleDevice(SensorWriter writer, ref Device device, ref Tally tally)
    {
        var handle = device.Handle;
        uint value;

        if (device.Utilization.IsValid)
        {
            NvmlUtilization utilization;
            if (tally.Check(_api.DeviceGetUtilizationRates(handle, &utilization)))
            {
                writer.Set(device.Utilization, utilization.Gpu);
                writer.Set(device.MemoryUtilization, utilization.Memory);
            }
        }

        if (device.MemoryTotal.IsValid)
        {
            SampleMemory(writer, ref device, ref tally);
        }

        if (device.Temperature.IsValid)
        {
            SampleTemperature(writer, handle, device.TemperatureV, device.Temperature, ref tally);
        }

        if (device.Power.IsValid && tally.Check(_api.DeviceGetPowerUsage(handle, &value)))
        {
            writer.Set(device.Power, value / 1000.0); // mW
        }

        SampleClock(writer, handle, NvmlClock.Graphics, device.CoreClock, ref tally);
        SampleClock(writer, handle, NvmlClock.Sm, device.SmClock, ref tally);
        SampleClock(writer, handle, NvmlClock.Memory, device.MemoryClock, ref tally);

        uint period;
        if (device.Encoder.IsValid && tally.Check(_api.DeviceGetEncoderUtilization(handle, &value, &period)))
        {
            writer.Set(device.Encoder, value);
        }

        if (device.Decoder.IsValid && tally.Check(_api.DeviceGetDecoderUtilization(handle, &value, &period)))
        {
            writer.Set(device.Decoder, value);
        }

        if (device.Fan.IsValid && tally.Check(_api.DeviceGetFanSpeed(handle, &value)))
        {
            writer.Set(device.Fan, value);
        }

        // On demand only (SensorCost.High): the call costs more than all other sensors together.
        if (device.Energy.IsValid && writer.IsActive(device.Energy))
        {
            ulong millijoules;
            if (tally.Check(_api.DeviceGetTotalEnergyConsumption(handle, &millijoules)))
            {
                writer.Set(device.Energy, millijoules / 1000.0);
            }
        }
    }

    private void SampleMemory(SensorWriter writer, ref Device device, ref Tally tally)
    {
        if (device.MemoryV2)
        {
            // In/out struct: the version must be set on every call.
            var memory = new NvmlMemoryV2 { Version = NvmlMemoryV2.Version2 };
            if (tally.Check(_api.DeviceGetMemoryInfoV2(device.Handle, &memory)))
            {
                writer.Set(device.MemoryUsed, memory.Used);
                writer.Set(device.MemoryReserved, memory.Reserved);
                writer.Set(device.MemoryTotal, memory.Total);
            }

            return;
        }

        NvmlMemory legacy;
        if (tally.Check(_api.DeviceGetMemoryInfo(device.Handle, &legacy)))
        {
            writer.Set(device.MemoryUsed, legacy.Used);
            writer.Set(device.MemoryTotal, legacy.Total);
        }
    }

    private void SampleClock(SensorWriter writer, nint handle, int clock, SensorHandle sensor, ref Tally tally)
    {
        uint megahertz;
        if (sensor.IsValid && tally.Check(_api.DeviceGetClockInfo(handle, clock, &megahertz)))
        {
            writer.Set(sensor, megahertz * 1_000_000.0);
        }
    }

    private void SampleTemperature(SensorWriter writer, nint handle, bool versioned, SensorHandle sensor,
        ref Tally tally)
    {
        if (versioned)
        {
            // In/out struct: version and sensor must be set on every call.
            var temperature = new NvmlTemperature
            {
                Version = NvmlTemperature.Version1,
                SensorType = NvmlTemperature.SensorGpu,
            };
            if (tally.Check(_api.DeviceGetTemperatureV(handle, &temperature)))
            {
                writer.Set(sensor, temperature.Temperature);
            }

            return;
        }

        uint celsius;
        if (tally.Check(_api.DeviceGetTemperature(handle, NvmlTemperature.SensorGpu, &celsius)))
        {
            writer.Set(sensor, celsius);
        }
    }

    private Device DiscoverDevice(ISensorRegistrar registrar, uint index, nint handle, string? driver,
        HashSet<ComponentId> seen)
    {
        var device = new Device { Handle = handle };
        var properties = new Dictionary<string, string> { [ComponentProperties.Vendor] = "NVIDIA" };

        // The PCI address comes first: it decides whether the GPU is asleep before anything else is asked of it.
        PciAddress? address = null;
        NvmlPciInfo pci;
        if (_api.DeviceGetPciInfoV3 != null && _api.DeviceGetPciInfoV3(handle, &pci) == NvmlReturn.Success &&
            PciAddress.TryParse(NvmlApi.DecodeString(new ReadOnlySpan<byte>(pci.BusId, NvmlPciInfo.BusIdLength)),
                out var parsed))
        {
            address = parsed;
            properties[ComponentProperties.PciAddress] = parsed.ToString();
            properties[ComponentProperties.PciVendorId] = ComponentProperties.FormatPciId((ushort)pci.PciDeviceId);
            properties[ComponentProperties.PciDeviceId] =
                ComponentProperties.FormatPciId((ushort)(pci.PciDeviceId >> 16));
            properties["pci-subsystem-id"] = string.Create(CultureInfo.InvariantCulture, $"{pci.PciSubSystemId:x8}");
        }

        if (address is { } pciAddress)
        {
            if (!seen.Add(ComponentIds.GpuByPci(pciAddress)))
            {
                return device; // The same GPU listed twice: the first entry has it.
            }

            device.PowerState = _options.OpenPowerState(pciAddress);
            if (device.PowerState?.IsSuspended() == true)
            {
                registrar.AddComponent(new ComponentInfo(ComponentIds.GpuByPci(pciAddress), ComponentKind.Gpu,
                    "NVIDIA GPU", ComponentIds.System, properties));
                registrar.AddDiagnostic($"GPU {pciAddress} is runtime-suspended; its NVML sensors are added when it " +
                    "wakes, so HELM does not wake it.");
                device.WaitsForWake = true;
                return device;
            }
        }

        var uuid = ReadDeviceString(_api.DeviceGetUuid, handle, NvmlApi.UuidLength);
        var name = ReadDeviceString(_api.DeviceGetName, handle, NvmlApi.NameLength);
        // Without a usable PCI address the UUID is still stable across restarts, just not mergeable with OS counters.
        var id = address is { } known
            ? ComponentIds.GpuByPci(known)
            : ComponentIds.GpuByKey(uuid ?? string.Create(CultureInfo.InvariantCulture, $"nvml-{index}"));
        if (address is null && !seen.Add(id))
        {
            return device;
        }

        if (name is not null)
        {
            properties[ComponentProperties.Model] = name;
        }

        if (uuid is not null)
        {
            properties[ComponentProperties.Uuid] = uuid;
        }

        if (driver is not null)
        {
            properties[ComponentProperties.Driver] = driver;
        }

        uint milliwatts;
        if (_api.DeviceGetPowerManagementLimit != null &&
            _api.DeviceGetPowerManagementLimit(handle, &milliwatts) == NvmlReturn.Success)
        {
            properties[ComponentProperties.PowerLimitWatts] = ComponentProperties.FormatNumber(milliwatts / 1000.0);
        }

        registrar.AddComponent(new ComponentInfo(id, ComponentKind.Gpu, name ?? "NVIDIA GPU", ComponentIds.System,
            properties));

        var supports = new Probe(_api, handle, _set);
        if (supports.Lost)
        {
            // A GPU that fell off the bus during discovery would report "lost" on every sample and force endless
            // rediscovery; it stays without sensors until the next topology change.
            registrar.AddDiagnostic($"{name ?? "NVIDIA GPU"} ({id}) reports GPU_IS_LOST; it has no sensors.");
            return device;
        }

        if (supports.Utilization)
        {
            device.Utilization = Add(registrar, id, "utilization", "GPU", SensorKind.Utilization,
                SensorRole.GpuUtilization);
            device.MemoryUtilization = Add(registrar, id, "memory/utilization", "Memory controller",
                SensorKind.Utilization);
        }

        if (supports.Memory)
        {
            // v2 "used" is allocated memory only; v1 "used" includes the driver/firmware reservation.
            device.MemoryV2 = supports.MemoryV2;
            device.MemoryUsed = Add(registrar, id, "memory/used", "Memory used", SensorKind.Data,
                SensorRole.GpuMemoryUsed);
            if (supports.MemoryV2)
            {
                device.MemoryReserved = Add(registrar, id, "memory/reserved", "Memory reserved by driver",
                    SensorKind.Data);
            }

            device.MemoryTotal = Add(registrar, id, "memory/total", "Memory total", SensorKind.Data,
                SensorRole.GpuMemoryTotal);
        }

        if (supports.TemperatureV || supports.Temperature)
        {
            device.TemperatureV = supports.TemperatureV;
            device.Temperature = Add(registrar, id, "temperature", "GPU", SensorKind.Temperature,
                SensorRole.GpuTemperature);
        }

        if (supports.Power)
        {
            device.Power = Add(registrar, id, "power", "Board power", SensorKind.Power, SensorRole.GpuPower);
        }

        if (supports.CoreClock)
        {
            device.CoreClock = Add(registrar, id, "clock/core", "Core clock", SensorKind.Clock,
                SensorRole.GpuCoreClock);
        }

        if (supports.SmClock)
        {
            device.SmClock = Add(registrar, id, "clock/sm", "SM clock", SensorKind.Clock);
        }

        if (supports.MemoryClock)
        {
            device.MemoryClock = Add(registrar, id, "clock/memory", "Memory clock", SensorKind.Clock);
        }

        if (supports.Encoder)
        {
            device.Encoder = Add(registrar, id, "encoder", "Video encode", SensorKind.Utilization);
        }

        if (supports.Decoder)
        {
            device.Decoder = Add(registrar, id, "decoder", "Video decode", SensorKind.Utilization);
        }

        if (supports.Fan)
        {
            // nvmlDeviceGetFanSpeed is the intended duty of fan 0 in percent of the product's maximum noise-tolerance
            // speed: it may exceed 100 % and does not show a blocked fan. Stored as reported, under GpuFanControl
            // (duty), not GpuFanSpeed, which means a measured speed (hwmon RPM).
            device.Fan = Add(registrar, id, "fan", "Fan target duty", SensorKind.FanControl, SensorRole.GpuFanControl);
        }

        if (supports.Energy)
        {
            device.Energy = Add(registrar, id, "energy", "Energy since driver load", SensorKind.Energy,
                cost: SensorCost.High);
        }

        return device;
    }

    private static SensorHandle Add(ISensorRegistrar registrar, ComponentId component, string key, string name,
        SensorKind kind, SensorRole role = SensorRole.None, SensorCost cost = SensorCost.Low) =>
        registrar.AddSensor(new SensorInfo(component, key, name, kind, role, cost));

    private string? ReadDriverVersion()
    {
        if (_api.SystemGetDriverVersion == null)
        {
            return null;
        }

        var buffer = stackalloc byte[NvmlApi.DriverVersionLength];
        return _api.SystemGetDriverVersion(buffer, NvmlApi.DriverVersionLength) == NvmlReturn.Success
            ? NullIfEmpty(NvmlApi.DecodeString(new ReadOnlySpan<byte>(buffer, NvmlApi.DriverVersionLength)))
            : null;
    }

    private static string? ReadDeviceString(delegate* unmanaged[Cdecl]<nint, byte*, uint, int> function, nint handle,
        int length)
    {
        if (function == null)
        {
            return null;
        }

        var buffer = stackalloc byte[length];
        return function(handle, buffer, (uint)length) == NvmlReturn.Success
            ? NullIfEmpty(NvmlApi.DecodeString(new ReadOnlySpan<byte>(buffer, length)))
            : null;
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    /// <summary>Outcome of the NVML calls of one sample.</summary>
    private struct Tally
    {
        public int Succeeded;
        public int Failed;
        public bool Lost;

        public bool Check(int result)
        {
            if (result == NvmlReturn.Success)
            {
                Succeeded++;
                return true;
            }

            Failed++;
            Lost |= result == NvmlReturn.GpuIsLost;
            return false;
        }
    }

    /// <summary>
    /// Calls each sensor group's NVML function of one <see cref="NvmlSensorSet"/> once at discovery and records
    /// whether it answered. Only those are declared: NOT_SUPPORTED, NO_PERMISSION or a missing export means the
    /// sensor does not exist here.
    /// </summary>
    private sealed class Probe
    {
        public Probe(NvmlApi api, nint handle, NvmlSensorSet set)
        {
            uint value, period;
            if (set == NvmlSensorSet.Slow)
            {
                ulong energy;
                Fan = api.DeviceGetFanSpeed != null && Ok(api.DeviceGetFanSpeed(handle, &value));
                Energy = api.DeviceGetTotalEnergyConsumption != null &&
                    Ok(api.DeviceGetTotalEnergyConsumption(handle, &energy));
                return;
            }

            NvmlUtilization utilization;
            NvmlMemory memory;
            var memoryV2 = new NvmlMemoryV2 { Version = NvmlMemoryV2.Version2 };
            var temperature = new NvmlTemperature
            {
                Version = NvmlTemperature.Version1,
                SensorType = NvmlTemperature.SensorGpu,
            };

            Utilization = api.DeviceGetUtilizationRates != null &&
                Ok(api.DeviceGetUtilizationRates(handle, &utilization));
            MemoryV2 = api.DeviceGetMemoryInfoV2 != null && Ok(api.DeviceGetMemoryInfoV2(handle, &memoryV2));
            Memory = MemoryV2 || (api.DeviceGetMemoryInfo != null && Ok(api.DeviceGetMemoryInfo(handle, &memory)));
            // nvmlDeviceGetTemperature is deprecated since NVML 13; prefer the versioned call where it exists.
            TemperatureV = api.DeviceGetTemperatureV != null && Ok(api.DeviceGetTemperatureV(handle, &temperature));
            Temperature = !TemperatureV && api.DeviceGetTemperature != null &&
                Ok(api.DeviceGetTemperature(handle, NvmlTemperature.SensorGpu, &value));
            Power = api.DeviceGetPowerUsage != null && Ok(api.DeviceGetPowerUsage(handle, &value));
            CoreClock = api.DeviceGetClockInfo != null &&
                Ok(api.DeviceGetClockInfo(handle, NvmlClock.Graphics, &value));
            SmClock = api.DeviceGetClockInfo != null && Ok(api.DeviceGetClockInfo(handle, NvmlClock.Sm, &value));
            MemoryClock = api.DeviceGetClockInfo != null &&
                Ok(api.DeviceGetClockInfo(handle, NvmlClock.Memory, &value));
            Encoder = api.DeviceGetEncoderUtilization != null &&
                Ok(api.DeviceGetEncoderUtilization(handle, &value, &period));
            Decoder = api.DeviceGetDecoderUtilization != null &&
                Ok(api.DeviceGetDecoderUtilization(handle, &value, &period));
        }

        /// <summary>Some call reported NVML_ERROR_GPU_IS_LOST.</summary>
        public bool Lost { get; private set; }

        public bool Utilization { get; }
        public bool Memory { get; }
        public bool MemoryV2 { get; }
        public bool TemperatureV { get; }
        public bool Temperature { get; }
        public bool Power { get; }
        public bool CoreClock { get; }
        public bool SmClock { get; }
        public bool MemoryClock { get; }
        public bool Encoder { get; }
        public bool Decoder { get; }
        public bool Fan { get; }
        public bool Energy { get; }

        private bool Ok(int result)
        {
            Lost |= result == NvmlReturn.GpuIsLost;
            return result == NvmlReturn.Success;
        }
    }

    private struct Device
    {
        public nint Handle;
        public bool TemperatureV;
        public bool MemoryV2;

        /// <summary>Runtime power state, or null when the OS offers none (then the GPU is always read).</summary>
        public IGpuPowerState? PowerState;

        /// <summary>Suspended at discovery: declared without sensors until it wakes.</summary>
        public bool WaitsForWake;

        public SensorHandle Utilization, MemoryUtilization, MemoryUsed, MemoryReserved, MemoryTotal;
        public SensorHandle Temperature, Power;
        public SensorHandle CoreClock, SmClock, MemoryClock, Encoder, Decoder, Fan, Energy;

        public readonly bool HasSensors => Utilization.IsValid || MemoryTotal.IsValid || Temperature.IsValid ||
            Power.IsValid || CoreClock.IsValid || SmClock.IsValid || MemoryClock.IsValid || Encoder.IsValid ||
            Decoder.IsValid || Fan.IsValid || Energy.IsValid;
    }
}
