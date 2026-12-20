using System.Globalization;
using Helm.Core.Sensors;

namespace Helm.App.DesignData;

/// <summary>One synthetic sensor: its declaration and its value as a function of the age before the anchor.</summary>
public sealed record SyntheticSensor(SensorInfo Info, Func<double, double> Signal)
{
    public SensorId Id => SensorId.Create(Info.Component, Info.Key);
}

/// <summary>
/// A sensor provider that produces the <see cref="SyntheticSignals"/> for a machine like the development box: one CPU
/// package with per-core clocks and EMI-like power (per-core power on demand), memory with swap, commit and PSI-like
/// pressure, a discrete GPU with NVML- and D3D-style sensors (engines, fan) and an integrated GPU, three disks with
/// temperatures, two network interfaces, a battery, an ACPI-like thermal zone and a platform-specific counter. Sensor
/// keys follow the real providers, so pages see the same shapes as with live data. Sensors whose role is listed as
/// missing are not declared, so tests can check that the UI shows a dash for them.
/// </summary>
public sealed class SyntheticSensorProvider : ISensorProvider
{
    private const double MiB = 1024 * 1024;
    private const double GiB = 1024 * MiB;

    private static readonly ComponentId GpuId = new("gpu/pci-0000:01:00.0");
    private static readonly ComponentId IntegratedGpuId = new("gpu/pci-0000:7c:00.0");
    private static readonly ComponentId BatteryId = ComponentIds.Battery("BAT0");
    private static readonly ComponentId ThermalZoneId = ComponentIds.Other("thermal", "acpi-tz00");

    private static readonly (ComponentId Id, string Name, string Model, double CapacityBytes, double Temperature)[] Disks =
    [
        (ComponentIds.Disk("nvme0"), "Samsung SSD 990 PRO 2TB", "Samsung SSD 990 PRO 2TB", 2e12, 44),
        (ComponentIds.Disk("nvme1"), "WD_BLACK SN850X 4000GB", "WD_BLACK SN850X 4000GB", 4e12, 49),
        (ComponentIds.Disk("sda"), "ST8000VN004", "Seagate IronWolf ST8000VN004", 8e12, 36),
    ];

    private static readonly (ComponentId Id, string Name, string Description, string Kind, double Share, double LinkBitsPerSecond)[] Interfaces =
    [
        (ComponentIds.NetworkInterface("ethernet"), "Ethernet", "Intel(R) Ethernet Controller I226-V", "Ethernet", 0.92, 2.5e9),
        (ComponentIds.NetworkInterface("wi-fi"), "Wi-Fi", "MediaTek Wi-Fi 7 MT7927", "Wireless", 0.08, 2.4e9),
    ];

    private readonly SyntheticSignals _signals;
    private readonly TimeProvider _time;
    private readonly int _logicalProcessors;
    private readonly bool _battery;
    private SensorHandle[] _handles = [];
    private bool[] _onDemand = [];

    public SyntheticSensorProvider(SyntheticSignals signals, TimeProvider time, int logicalProcessors,
        IReadOnlySet<SensorRole>? missingRoles = null, bool battery = true)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfNegative(logicalProcessors);
        _signals = signals;
        _time = time;
        _logicalProcessors = logicalProcessors;
        _battery = battery;
        Sensors = CreateSensors(logicalProcessors, battery)
            .Where(s => missingRoles is null || !missingRoles.Contains(s.Info.Role))
            .ToArray();
    }

    public string Name => "demo";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    /// <summary>The declared sensors, in declaration order.</summary>
    public IReadOnlyList<SyntheticSensor> Sensors { get; }

    public void Discover(ISensorRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        foreach (var component in CreateComponents(_logicalProcessors, _battery))
        {
            registrar.AddComponent(component);
        }

        _handles = new SensorHandle[Sensors.Count];
        _onDemand = new bool[Sensors.Count];
        for (var i = 0; i < Sensors.Count; i++)
        {
            _handles[i] = registrar.AddSensor(Sensors[i].Info);
            _onDemand[i] = Sensors[i].Info.Cost == SensorCost.High;
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        var age = _signals.AgeOf(_time.GetUtcNow());
        for (var i = 0; i < _handles.Length; i++)
        {
            // On-demand sensors are read only while someone requests them, like the real expensive ones.
            if (!_onDemand[i] || writer.IsActive(_handles[i]))
            {
                writer.Set(_handles[i], Sensors[i].Signal(age));
            }
        }

        return SampleStatus.Ok;
    }

    public void Dispose()
    {
    }

    private static Dictionary<string, string> Properties(params (string Key, string Value)[] pairs)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            properties[key] = value;
        }

        return properties;
    }

    private static string Integer(double value) => ComponentProperties.FormatInteger((ulong)value);

    private static IEnumerable<ComponentInfo> CreateComponents(int logicalProcessors, bool battery)
    {
        yield return new ComponentInfo(ComponentIds.System, ComponentKind.System, "workstation");
        yield return new ComponentInfo(ComponentIds.Cpu, ComponentKind.Cpu, "AMD Ryzen 9 9950X3D", ComponentIds.System,
            Properties(
                (ComponentProperties.Model, "AMD Ryzen 9 9950X3D 16-Core Processor"),
                (ComponentProperties.Vendor, "AuthenticAMD"),
                (ComponentProperties.LogicalProcessors, Integer(logicalProcessors)),
                (ComponentProperties.PhysicalCores, Integer(Math.Max(1, logicalProcessors / 2)))));
        yield return new ComponentInfo(ComponentIds.CpuPackage(0), ComponentKind.CpuPackage, "Package 0",
            ComponentIds.Cpu);
        yield return new ComponentInfo(ComponentIds.Memory, ComponentKind.Memory, "Memory", ComponentIds.System);
        yield return new ComponentInfo(GpuId, ComponentKind.Gpu, "NVIDIA GeForce RTX 4090", ComponentIds.System,
            Properties(
                (ComponentProperties.Vendor, "NVIDIA"),
                (ComponentProperties.PciAddress, "0000:01:00.0"),
                (ComponentProperties.PciVendorId, "10de"),
                (ComponentProperties.PciDeviceId, "2684"),
                (ComponentProperties.DedicatedMemoryBytes, Integer(SyntheticSignals.GpuMemoryTotalBytes)),
                (ComponentProperties.PowerLimitWatts, ComponentProperties.FormatNumber(450)),
                (ComponentProperties.Driver, "581.29")));
        yield return new ComponentInfo(IntegratedGpuId, ComponentKind.Gpu, "AMD Radeon(TM) Graphics",
            ComponentIds.System,
            Properties(
                (ComponentProperties.Vendor, "AMD"),
                (ComponentProperties.PciAddress, "0000:7c:00.0"),
                (ComponentProperties.PciVendorId, "1002"),
                (ComponentProperties.PciDeviceId, "13c0"),
                (ComponentProperties.DedicatedMemoryBytes, Integer(512 * MiB)),
                (ComponentProperties.SharedMemoryBytes, Integer(32 * GiB)),
                (ComponentProperties.Driver, "32.0.21025.1024")));
        yield return new ComponentInfo(ComponentIds.Network, ComponentKind.Network, "Network", ComponentIds.System);
        foreach (var nic in Interfaces)
        {
            yield return new ComponentInfo(nic.Id, ComponentKind.NetworkInterface, nic.Name, ComponentIds.Network,
                Properties(
                    (ComponentProperties.Description, nic.Description),
                    (ComponentProperties.InterfaceKind, nic.Kind)));
        }

        yield return new ComponentInfo(ComponentIds.Storage, ComponentKind.Storage, "Storage", ComponentIds.System);
        foreach (var disk in Disks)
        {
            yield return new ComponentInfo(disk.Id, ComponentKind.Disk, disk.Name, ComponentIds.Storage,
                Properties(
                    (ComponentProperties.Model, disk.Model),
                    (ComponentProperties.CapacityBytes, Integer(disk.CapacityBytes))));
        }

        if (battery)
        {
            yield return new ComponentInfo(BatteryId, ComponentKind.Battery, "Battery", ComponentIds.System,
                Properties((ComponentProperties.Model, "DEMO-BAT 70Wh"), (ComponentProperties.Vendor, "Demo")));
        }

        yield return new ComponentInfo(ThermalZoneId, ComponentKind.ThermalZone, "ACPI thermal zone TZ00",
            ComponentIds.System);
    }

    private static IEnumerable<SyntheticSensor> CreateSensors(int logicalProcessors, bool battery)
    {
        // CPU: totals, breakdown and PSI-like pressure on "cpu"; per-core, temperature and EMI-like power on "cpu/0".
        yield return new(new(ComponentIds.Cpu, "utilization", "Total", SensorKind.Utilization,
            SensorRole.CpuTotalUtilization), SyntheticSignals.Cpu);
        yield return new(new(ComponentIds.Cpu, "user", "User", SensorKind.Utilization),
            static t => SyntheticSignals.Cpu(t) * 0.71);
        yield return new(new(ComponentIds.Cpu, "system", "System", SensorKind.Utilization),
            static t => SyntheticSignals.Cpu(t) * 0.25);
        yield return new(new(ComponentIds.Cpu, "irq", "Interrupts", SensorKind.Utilization),
            static t => SyntheticSignals.Cpu(t) * 0.025);
        yield return new(new(ComponentIds.Cpu, "softirq", "Deferred interrupts", SensorKind.Utilization),
            static t => SyntheticSignals.Cpu(t) * 0.015);
        yield return new(new(ComponentIds.Cpu, "clock", "Average clock", SensorKind.Clock,
            SensorRole.CpuAverageClock), SyntheticSignals.CpuClock);
        yield return new(new(ComponentIds.Cpu, "pressure/some", "Pressure (some)", SensorKind.Pressure),
            SyntheticSignals.CpuPressure);

        var package = ComponentIds.CpuPackage(0);
        yield return new(new(package, "temperature", "Package", SensorKind.Temperature,
            SensorRole.CpuPackageTemperature), SyntheticSignals.CpuTemperature);
        yield return new(new(package, "power", "Package power", SensorKind.Power, SensorRole.CpuPackagePower),
            SyntheticSignals.CpuPackagePower);
        yield return new(new(package, "energy", "Package energy", SensorKind.Energy),
            static t => SyntheticSignals.Energy(t, 70, 4.1e7));
        for (var core = 0; core < logicalProcessors; core++)
        {
            var index = core;
            yield return new(new(package, Invariant($"core/{core}/utilization"), Invariant($"Core {core}"),
                SensorKind.Utilization, SensorRole.CpuCoreUtilization), t => SyntheticSignals.CoreLoad(t, index));
        }

        for (var core = 0; core < logicalProcessors; core++)
        {
            var index = core;
            yield return new(new(package, Invariant($"core/{core}/clock"), Invariant($"Core {core} clock"),
                SensorKind.Clock, SensorRole.CpuCoreClock), t => SyntheticSignals.CoreClock(t, index));
        }

        for (var core = 0; core < logicalProcessors / 2; core++)
        {
            var index = core;
            yield return new(new(package, Invariant($"physical-core/{core}/power"),
                Invariant($"Physical core {core} power"), SensorKind.Power, SensorRole.None, SensorCost.High),
                t => SyntheticSignals.PhysicalCorePower(t, index));
        }

        // Memory, as the standard memory provider declares it, plus PSI-like pressure.
        static double Used(double t) => SyntheticSignals.MemoryPercent(t) / 100 * SyntheticSignals.MemoryTotalBytes;
        yield return new(new(ComponentIds.Memory, "used", "Used", SensorKind.Data, SensorRole.MemoryUsed), Used);
        yield return new(new(ComponentIds.Memory, "utilization", "Load", SensorKind.Utilization,
            SensorRole.MemoryUtilization), SyntheticSignals.MemoryPercent);
        yield return new(new(ComponentIds.Memory, "total", "Total", SensorKind.Data, SensorRole.MemoryTotal),
            static _ => SyntheticSignals.MemoryTotalBytes);
        yield return new(new(ComponentIds.Memory, "available", "Available", SensorKind.Data,
            SensorRole.MemoryAvailable), static t => SyntheticSignals.MemoryTotalBytes - Used(t));
        yield return new(new(ComponentIds.Memory, "cached", "Cached", SensorKind.Data),
            static t => (17.5 + 1.5 * SyntheticSignals.Noise(t / 900, 60)) * GiB);
        yield return new(new(ComponentIds.Memory, "swap/total", "Swap total", SensorKind.Data, SensorRole.SwapTotal),
            static _ => 16 * GiB);
        yield return new(new(ComponentIds.Memory, "swap/used", "Swap used", SensorKind.Data, SensorRole.SwapUsed),
            static t => (1.1 + 0.3 * SyntheticSignals.Noise(t / 3000, 61)) * GiB);
        yield return new(new(ComponentIds.Memory, "commit/total", "Committed", SensorKind.Data,
            SensorRole.CommitTotal), static t => Used(t) + 9 * GiB);
        yield return new(new(ComponentIds.Memory, "commit/limit", "Commit limit", SensorKind.Data,
            SensorRole.CommitLimit), static _ => SyntheticSignals.MemoryTotalBytes + 16 * GiB);
        yield return new(new(ComponentIds.Memory, "pressure/some", "Pressure (some)", SensorKind.Pressure),
            static t => SyntheticSignals.MemoryPressure(t, full: false));
        yield return new(new(ComponentIds.Memory, "pressure/full", "Pressure (full)", SensorKind.Pressure),
            static t => SyntheticSignals.MemoryPressure(t, full: true));

        // Discrete GPU: NVML keys first (they keep the roles), then the D3D counters on the same component.
        yield return new(new(GpuId, "utilization", "GPU", SensorKind.Utilization, SensorRole.GpuUtilization),
            SyntheticSignals.Gpu);
        yield return new(new(GpuId, "memory/utilization", "Memory controller", SensorKind.Utilization),
            static t => 4 + 0.3 * SyntheticSignals.Gpu(t));
        yield return new(new(GpuId, "memory/used", "Memory used", SensorKind.Data, SensorRole.GpuMemoryUsed),
            static t => (5.6 + 0.04 * SyntheticSignals.Gpu(t)) * GiB);
        yield return new(new(GpuId, "memory/total", "Memory total", SensorKind.Data, SensorRole.GpuMemoryTotal),
            static _ => SyntheticSignals.GpuMemoryTotalBytes);
        yield return new(new(GpuId, "temperature", "GPU", SensorKind.Temperature, SensorRole.GpuTemperature),
            SyntheticSignals.GpuTemperature);
        yield return new(new(GpuId, "power", "Board power", SensorKind.Power, SensorRole.GpuPower),
            SyntheticSignals.GpuPower);
        yield return new(new(GpuId, "clock/core", "Core clock", SensorKind.Clock, SensorRole.GpuCoreClock),
            static t => (1.2 + 0.045 * SyntheticSignals.Gpu(t)) * 1e9);
        yield return new(new(GpuId, "clock/memory", "Memory clock", SensorKind.Clock), static _ => 10_501e6);
        yield return new(new(GpuId, "fan", "Fan target duty", SensorKind.FanControl, SensorRole.GpuFanControl),
            static t => 30 + 0.3 * SyntheticSignals.Gpu(t));
        yield return new(new(GpuId, "encoder", "Video encode", SensorKind.Utilization), static _ => 0);
        yield return new(new(GpuId, "decoder", "Video decode", SensorKind.Utilization),
            static t => SyntheticSignals.GpuEngine(t, 2));
        yield return new(new(GpuId, "energy", "Energy since driver load", SensorKind.Energy, SensorRole.None,
            SensorCost.High), static t => SyntheticSignals.Energy(t, 85, 2.4e7));
        yield return new(new(GpuId, "d3d/utilization", "D3D utilization", SensorKind.Utilization),
            SyntheticSignals.Gpu);
        string[] engineKeys = ["3d", "copy", "video-decode", "video-encode", "compute"];
        string[] engineNames = ["D3D 3D engine", "D3D copy engine", "D3D video decode", "D3D video encode", "D3D compute"];
        for (var engine = 0; engine < engineKeys.Length; engine++)
        {
            var index = engine;
            yield return new(new(GpuId, "d3d/engine/" + engineKeys[engine], engineNames[engine], SensorKind.Utilization),
                t => SyntheticSignals.GpuEngine(t, index));
        }

        yield return new(new(GpuId, "d3d/memory/dedicated-used", "D3D dedicated memory used", SensorKind.Data),
            static t => (5.7 + 0.04 * SyntheticSignals.Gpu(t)) * GiB);
        yield return new(new(GpuId, "d3d/memory/shared-used", "D3D shared memory used", SensorKind.Data),
            static _ => 410 * MiB);
        yield return new(new(GpuId, "d3d/fan", "D3D fan", SensorKind.FanSpeed, SensorRole.GpuFanSpeed),
            static t => 1100 + 9 * SyntheticSignals.Gpu(t));

        // Integrated GPU: D3D counters only.
        yield return new(new(IntegratedGpuId, "d3d/utilization", "D3D utilization", SensorKind.Utilization,
            SensorRole.GpuUtilization), SyntheticSignals.IntegratedGpu);
        yield return new(new(IntegratedGpuId, "d3d/engine/3d", "D3D 3D engine", SensorKind.Utilization),
            SyntheticSignals.IntegratedGpu);
        yield return new(new(IntegratedGpuId, "d3d/engine/copy", "D3D copy engine", SensorKind.Utilization),
            static t => 0.4 * SyntheticSignals.Noise(t / 7, 35));
        yield return new(new(IntegratedGpuId, "d3d/engine/video-decode", "D3D video decode", SensorKind.Utilization),
            static _ => 0);
        yield return new(new(IntegratedGpuId, "d3d/memory/dedicated-used", "D3D dedicated memory used",
            SensorKind.Data, SensorRole.GpuMemoryUsed), static _ => 182 * MiB);
        yield return new(new(IntegratedGpuId, "d3d/memory/dedicated-total", "D3D dedicated memory", SensorKind.Data,
            SensorRole.GpuMemoryTotal), static _ => 512 * MiB);
        yield return new(new(IntegratedGpuId, "d3d/memory/shared-used", "D3D shared memory used", SensorKind.Data),
            static t => (420 + 30 * SyntheticSignals.Noise(t / 40, 36)) * MiB);
        yield return new(new(IntegratedGpuId, "d3d/temperature", "D3D temperature", SensorKind.Temperature,
            SensorRole.GpuTemperature), static t => 41 + 0.3 * SyntheticSignals.IntegratedGpu(t));
        yield return new(new(IntegratedGpuId, "d3d/clock", "D3D engine clock", SensorKind.Clock,
            SensorRole.GpuCoreClock), static t => (0.6 + 0.08 * SyntheticSignals.IntegratedGpu(t)) * 1e9);

        // Network: totals, then one entry per interface.
        yield return new(new(ComponentIds.Network, "receive", "Receive", SensorKind.DataRate,
            SensorRole.NetworkTotalReceiveRate), static t => SyntheticSignals.NetworkMbit(t) * 1e6 / 8);
        yield return new(new(ComponentIds.Network, "send", "Send", SensorKind.DataRate,
            SensorRole.NetworkTotalSendRate), static t => SyntheticSignals.NetworkUploadMbit(t) * 1e6 / 8);
        foreach (var nic in Interfaces)
        {
            var share = nic.Share;
            var link = nic.LinkBitsPerSecond / 8;
            yield return new(new(nic.Id, "receive", "Receive", SensorKind.DataRate, SensorRole.NetworkReceiveRate),
                t => SyntheticSignals.NetworkMbit(t) * 1e6 / 8 * share);
            yield return new(new(nic.Id, "send", "Send", SensorKind.DataRate, SensorRole.NetworkSendRate),
                t => SyntheticSignals.NetworkUploadMbit(t) * 1e6 / 8 * share);
            yield return new(new(nic.Id, "receive-packets", "Packets received", SensorKind.Rate),
                t => SyntheticSignals.NetworkMbit(t) * 1e6 / 8 * share / 1200);
            yield return new(new(nic.Id, "send-packets", "Packets sent", SensorKind.Rate),
                t => SyntheticSignals.NetworkUploadMbit(t) * 1e6 / 8 * share / 600);
            yield return new(new(nic.Id, "link-speed", "Link speed", SensorKind.DataRate), _ => link);
        }

        // Storage: totals (as before), I/O pressure, then one entry per disk.
        yield return new(new(ComponentIds.Storage, "read", "Read", SensorKind.DataRate, SensorRole.DiskTotalReadRate),
            static t => SyntheticSignals.DiskMegabytes(t) * SyntheticSignals.DiskReadShare(t) * 1e6);
        yield return new(new(ComponentIds.Storage, "write", "Write", SensorKind.DataRate,
            SensorRole.DiskTotalWriteRate),
            static t => SyntheticSignals.DiskMegabytes(t) * (1 - SyntheticSignals.DiskReadShare(t)) * 1e6);
        yield return new(new(ComponentIds.Storage, "pressure/some", "I/O pressure (some)", SensorKind.Pressure),
            SyntheticSignals.IoPressure);
        for (var disk = 0; disk < Disks.Length; disk++)
        {
            var info = Disks[disk];
            var share = SyntheticSignals.DiskShare(disk);
            var temperature = info.Temperature;
            yield return new(new(info.Id, "read", "Read", SensorKind.DataRate, SensorRole.DiskReadRate),
                t => SyntheticSignals.DiskMegabytes(t) * SyntheticSignals.DiskReadShare(t) * 1e6 * share);
            yield return new(new(info.Id, "write", "Write", SensorKind.DataRate, SensorRole.DiskWriteRate),
                t => SyntheticSignals.DiskMegabytes(t) * (1 - SyntheticSignals.DiskReadShare(t)) * 1e6 * share);
            yield return new(new(info.Id, "read-ops", "Read operations", SensorKind.Rate),
                t => SyntheticSignals.DiskMegabytes(t) * SyntheticSignals.DiskReadShare(t) * 1e6 * share / 65536);
            yield return new(new(info.Id, "write-ops", "Write operations", SensorKind.Rate),
                t => SyntheticSignals.DiskMegabytes(t) * (1 - SyntheticSignals.DiskReadShare(t)) * 1e6 * share / 32768);
            yield return new(new(info.Id, "active", "Active time", SensorKind.Utilization, SensorRole.DiskActiveTime),
                t => Math.Clamp(SyntheticSignals.DiskMegabytes(t) * share * 1.6, 0, 100));
            yield return new(new(info.Id, "temperature", "Temperature", SensorKind.Temperature,
                SensorRole.DiskTemperature), t => temperature + 2 * SyntheticSignals.Noise(t / 120, 70));
        }

        if (battery)
        {
            yield return new(new(BatteryId, "level", "Charge", SensorKind.Level, SensorRole.BatteryLevel),
                SyntheticSignals.BatteryLevel);
            yield return new(new(BatteryId, "power", "Power", SensorKind.Power, SensorRole.BatteryPower),
                SyntheticSignals.BatteryPower);
            yield return new(new(BatteryId, "time-remaining", "Time remaining", SensorKind.Duration,
                SensorRole.BatteryTimeRemaining),
                static t => SyntheticSignals.BatteryLevel(t) / 100 * SyntheticSignals.BatteryFullJoules /
                    -SyntheticSignals.BatteryPower(t));
            yield return new(new(BatteryId, "remaining", "Remaining energy", SensorKind.Energy),
                static t => SyntheticSignals.BatteryLevel(t) / 100 * SyntheticSignals.BatteryFullJoules);
            yield return new(new(BatteryId, "full", "Full charge energy", SensorKind.Energy),
                static _ => SyntheticSignals.BatteryFullJoules);
            yield return new(new(BatteryId, "voltage", "Voltage", SensorKind.Voltage),
                static t => 15.2 + 0.01 * SyntheticSignals.BatteryLevel(t));
        }

        // Platform-specific sensors: shown generically (Hardware page, "More sensors").
        yield return new(new(ThermalZoneId, "temperature", "Temperature", SensorKind.Temperature),
            static t => 27.8 + 1.5 * SyntheticSignals.Noise(t / 300, 80));
        yield return new(new(ComponentIds.System, "demo/context-switches", "Context switches", SensorKind.Rate),
            static t => 85_000 + 40_000 * SyntheticSignals.Noise(t / 3, 81));
        yield return new(new(ComponentIds.System, "demo/processor-queue", "Processor queue length", SensorKind.Count),
            static t => Math.Round(3 * SyntheticSignals.Noise(t / 2, 82)));
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
