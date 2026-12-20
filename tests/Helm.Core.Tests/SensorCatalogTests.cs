using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorCatalogTests
{
    private static readonly ComponentId GpuA = new("gpu/pci-0000:01:00.0");
    private static readonly ComponentId GpuB = new("gpu/pci-0000:02:00.0");

    [Fact]
    public void Empty_catalog_has_version_zero_and_no_entries()
    {
        var empty = SensorCatalog.Empty;

        Assert.Equal(0, empty.Version);
        Assert.Empty(empty.Sensors);
        Assert.Empty(empty.Components);
        Assert.Null(empty.FindFirst(SensorRole.GpuTemperature));
        Assert.Empty(empty.FindAll(SensorRole.GpuTemperature));
        Assert.Empty(empty.GetSensors(ComponentIds.Cpu));
        Assert.Empty(empty.GetChildren(ComponentIds.System));
        Assert.False(empty.TryGetSensor(Id("cpu/utilization"), out _));
        Assert.False(empty.TryGetComponent(ComponentIds.Cpu, out _));
    }

    [Fact]
    public void Role_lookups_follow_provider_order()
    {
        var catalog = BuildCatalog();

        Assert.Equal("gpu/pci-0000:01:00.0/temperature", catalog.FindFirst(SensorRole.GpuTemperature)!.Id.Value);
        Assert.Equal("vendor", catalog.FindFirst(SensorRole.GpuTemperature)!.Provider);
        // The generic provider's temperature on GPU A duplicates the vendor's role there, so it lost the role.
        Assert.Equal([
            "gpu/pci-0000:01:00.0/temperature", "gpu/pci-0000:02:00.0/temperature",
        ], catalog.FindAll(SensorRole.GpuTemperature).Select(s => s.Id.Value));
        Assert.True(catalog.TryGetSensor(Id("gpu/pci-0000:01:00.0/generic-temperature"), out var generic));
        Assert.Equal(SensorRole.None, generic.Role);
        Assert.Equal(SensorKind.Temperature, generic.Kind);
        Assert.Null(catalog.FindFirst(SensorRole.BatteryLevel));
        Assert.Empty(catalog.FindAll(SensorRole.BatteryLevel));
        Assert.Null(catalog.FindFirst(SensorRole.None));
        Assert.Empty(catalog.FindAll(SensorRole.None));
    }

    [Fact]
    public void Role_exists_once_per_component_and_the_first_provider_keeps_it()
    {
        var nvml = new FakeProvider("nvml",
            Info(GpuA.Value, "utilization", role: SensorRole.GpuUtilization),
            Info(GpuA.Value, "memory/total", SensorKind.Data, SensorRole.GpuMemoryTotal));
        var d3d = new FakeProvider("windows.gpu",
            Info(GpuA.Value, "d3d/utilization", role: SensorRole.GpuUtilization),
            Info(GpuA.Value, "d3d/memory/total", SensorKind.Data, SensorRole.GpuMemoryTotal),
            Info(GpuB.Value, "d3d/memory/total", SensorKind.Data, SensorRole.GpuMemoryTotal));
        using var sampler = new SensorSampler([nvml, d3d], null, new FakeTimeProvider());

        sampler.Initialize();
        var catalog = sampler.Catalog;

        // Summing FindAll(GpuMemoryTotal) counts each GPU once: NVML for A, D3D for B (nobody else had it).
        Assert.Equal(["gpu/pci-0000:01:00.0/memory/total", "gpu/pci-0000:02:00.0/d3d/memory/total"],
            catalog.FindAll(SensorRole.GpuMemoryTotal).Select(s => s.Id.Value));
        Assert.Equal(["gpu/pci-0000:01:00.0/utilization"],
            catalog.FindAll(SensorRole.GpuUtilization).Select(s => s.Id.Value));
        Assert.Equal("nvml", catalog.FindFirst(GpuA, SensorRole.GpuUtilization)!.Provider);
        Assert.True(catalog.TryGetSensor(Id("gpu/pci-0000:01:00.0/d3d/utilization"), out var demoted));
        Assert.Equal(SensorRole.None, demoted.Role);
        Assert.Equal("windows.gpu", demoted.Provider);
    }

    [Fact]
    public void Per_core_roles_keep_one_sensor_per_core_on_the_shared_package_component()
    {
        // Regression: per-core sensors all live on cpu/0, so a plain one-role-per-component rule kept only core 0.
        using var sampler = new SensorSampler(
            [new Helm.Core.Sensors.Standard.CpuSensorProvider(new FakeCpuSource(4), new FakeCpuFrequencySource(4))],
            null, new FakeTimeProvider());

        sampler.Initialize();

        Assert.Equal(4, sampler.Catalog.FindAll(SensorRole.CpuCoreUtilization).Count);
        Assert.Equal(4, sampler.Catalog.FindAll(SensorRole.CpuCoreClock).Count);
    }

    [Fact]
    public void Duplicate_role_within_one_provider_keeps_the_first_declaration()
    {
        var provider = new FakeProvider("hwmon",
            Info(GpuA.Value, "temp1", SensorKind.Temperature, SensorRole.GpuTemperature),
            Info(GpuA.Value, "temp2", SensorKind.Temperature, SensorRole.GpuTemperature));
        using var sampler = new SensorSampler([provider], null, new FakeTimeProvider());

        sampler.Initialize();

        var only = Assert.Single(sampler.Catalog.FindAll(SensorRole.GpuTemperature));
        Assert.Equal("gpu/pci-0000:01:00.0/temp1", only.Id.Value);
    }

    [Fact]
    public void Role_moves_to_the_next_provider_when_the_first_one_stops_declaring_it()
    {
        var time = new FakeTimeProvider();
        var vendor = new FakeProvider("vendor", Info(GpuA.Value, "temperature", SensorKind.Temperature,
            SensorRole.GpuTemperature));
        var generic = new FakeProvider("generic", Info(GpuA.Value, "generic-temperature", SensorKind.Temperature,
            SensorRole.GpuTemperature));
        using var sampler = new SensorSampler([vendor, generic], null, time);

        sampler.SampleOnce();
        Assert.Equal("vendor", sampler.Catalog.FindFirst(GpuA, SensorRole.GpuTemperature)!.Provider);

        // The vendor library loses the device (driver unloaded): its sensors go, the generic one takes the role.
        vendor.Sensors = [];
        vendor.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        var only = Assert.Single(sampler.Catalog.FindAll(SensorRole.GpuTemperature));
        Assert.Equal("generic", only.Provider);
    }

    [Fact]
    public void Role_lookup_on_one_component()
    {
        var catalog = BuildCatalog();

        Assert.Equal("gpu/pci-0000:02:00.0/temperature",
            catalog.FindFirst(GpuB, SensorRole.GpuTemperature)!.Id.Value);
        Assert.Equal("gpu/pci-0000:01:00.0/temperature",
            catalog.FindFirst(GpuA, SensorRole.GpuTemperature)!.Id.Value);
        Assert.Null(catalog.FindFirst(GpuB, SensorRole.GpuPower));
        Assert.Null(catalog.FindFirst(new ComponentId("nope"), SensorRole.GpuTemperature));
    }

    [Fact]
    public void Sensors_and_children_by_component()
    {
        var catalog = BuildCatalog();

        Assert.Equal([
            "gpu/pci-0000:01:00.0/temperature", "gpu/pci-0000:01:00.0/fan",
            "gpu/pci-0000:01:00.0/generic-temperature",
        ], catalog.GetSensors(GpuA).Select(s => s.Id.Value));
        Assert.Equal([GpuA, GpuB], catalog.GetChildren(ComponentIds.System).Select(c => c.Id));
        Assert.Empty(catalog.GetChildren(GpuA));
        Assert.Empty(catalog.GetSensors(new ComponentId("nope")));
    }

    [Fact]
    public void Try_get_by_id()
    {
        var catalog = BuildCatalog();

        Assert.True(catalog.TryGetSensor(Id("gpu/pci-0000:01:00.0/fan"), out var fan));
        Assert.Equal(SensorKind.FanSpeed, fan.Kind);
        Assert.Equal(SensorUnit.RevolutionsPerMinute, fan.Unit);
        Assert.Equal(SensorCost.Medium, fan.Cost);
        Assert.Equal(GpuA, fan.Component);
        Assert.Equal("Fan", fan.Name);
        Assert.Equal("vendor", fan.Provider);
        Assert.Equal("gpu/pci-0000:01:00.0/fan [FanSpeed]", fan.ToString());
        Assert.True(catalog.TryGetComponent(GpuB, out var gpuB));
        Assert.Equal("GPU B", gpuB.Name);
        Assert.Equal("GPU B (gpu/pci-0000:02:00.0)", gpuB.ToString());
        Assert.False(catalog.TryGetSensor(Id("gpu/pci-0000:01:00.0/nope"), out _));
    }

    [Fact]
    public void Indices_match_positions()
    {
        var catalog = BuildCatalog();

        for (var i = 0; i < catalog.Sensors.Count; i++)
        {
            Assert.Equal(i, catalog.Sensors[i].Index);
        }
    }

    private static SensorCatalog BuildCatalog()
    {
        var vendor = new FakeProvider("vendor",
            Info(GpuA.Value, "temperature", SensorKind.Temperature, SensorRole.GpuTemperature),
            Info(GpuA.Value, "fan", SensorKind.FanSpeed, SensorRole.GpuFanSpeed, SensorCost.Medium, "Fan"),
            Info(GpuB.Value, "temperature", SensorKind.Temperature, SensorRole.GpuTemperature));
        vendor.Components.Add(new ComponentInfo(GpuA, ComponentKind.Gpu, "GPU A", ComponentIds.System));
        vendor.Components.Add(new ComponentInfo(GpuB, ComponentKind.Gpu, "GPU B", ComponentIds.System));
        var generic = new FakeProvider("generic",
            Info(GpuA.Value, "generic-temperature", SensorKind.Temperature, SensorRole.GpuTemperature));
        using var sampler = new SensorSampler([vendor, generic], null, new FakeTimeProvider());
        sampler.Initialize();
        return sampler.Catalog;
    }
}

public sealed class IdentifierTests
{
    [Theory]
    [InlineData("nvme0n1", "nvme0n1")]
    [InlineData("Ethernet 2", "ethernet_2")]
    [InlineData("{4F2A-BEEF}", "_4f2a-beef_")]
    [InlineData("PhysicalDrive0", "physicaldrive0")]
    [InlineData("a/b\\c", "a_b_c")]
    [InlineData("keep-_.:", "keep-_.:")]
    [InlineData("Ünïcödé", "_n_c_d_")]
    [InlineData(" lead", "_lead")]
    public void Sanitize_lowercases_and_replaces_everything_but_ascii_letters_digits_and_separators(string input,
        string expected)
    {
        Assert.Equal(expected, ComponentIds.Sanitize(input));
    }

    [Fact]
    public void Component_id_set_suffixes_sanitized_collisions_in_claim_order()
    {
        var ids = new ComponentIdSet();

        Assert.Equal("net/eth_0", ids.Claim(ComponentIds.NetworkInterface("Eth 0")).Value);
        Assert.Equal("net/eth_0-2", ids.Claim(ComponentIds.NetworkInterface("eth_0")).Value);
        Assert.Equal("net/eth_0-3", ids.Claim(ComponentIds.NetworkInterface("ETH 0")).Value);
        Assert.Equal("net/wlan0", ids.Claim(ComponentIds.NetworkInterface("wlan0")).Value);
    }

    [Fact]
    public void Component_id_set_skips_suffixes_that_a_real_key_already_claimed()
    {
        var ids = new ComponentIdSet();

        Assert.Equal("storage/sda-2", ids.Claim(ComponentIds.Disk("sda-2")).Value);
        Assert.Equal("storage/sda", ids.Claim(ComponentIds.Disk("sda")).Value);
        Assert.Equal("storage/sda-3", ids.Claim(ComponentIds.Disk("SDA")).Value);
    }

    [Fact]
    public void Component_id_set_is_per_discovery()
    {
        Assert.Equal("net/eth0", new ComponentIdSet().Claim(ComponentIds.NetworkInterface("eth0")).Value);
        Assert.Equal("net/eth0", new ComponentIdSet().Claim(ComponentIds.NetworkInterface("eth0")).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Sanitize_rejects_empty_segments(string input)
    {
        Assert.ThrowsAny<ArgumentException>(() => ComponentIds.Sanitize(input));
        Assert.ThrowsAny<ArgumentException>(() => ComponentIds.Sanitize(null!));
    }

    [Fact]
    public void Standard_component_ids()
    {
        Assert.Equal("system", ComponentIds.System.Value);
        Assert.Equal("cpu", ComponentIds.Cpu.Value);
        Assert.Equal("memory", ComponentIds.Memory.Value);
        Assert.Equal("net", ComponentIds.Network.Value);
        Assert.Equal("storage", ComponentIds.Storage.Value);
        Assert.Equal("cpu/0", ComponentIds.CpuPackage(0).Value);
        Assert.Equal("cpu/12", ComponentIds.CpuPackage(12).Value);
        Assert.Equal("gpu/igpu_0", ComponentIds.GpuByKey("iGPU 0").Value);
        Assert.Equal("storage/nvme0n1", ComponentIds.Disk("nvme0n1").Value);
        Assert.Equal("net/eth0", ComponentIds.NetworkInterface("eth0").Value);
        Assert.Equal("battery/bat0", ComponentIds.Battery("BAT0").Value);
        Assert.Equal("thermal_zone/acpi_tz", ComponentIds.Other("Thermal Zone", "ACPI/TZ").Value);
    }

    [Fact]
    public void Gpu_by_pci_uses_sysfs_notation()
    {
        Assert.Equal("gpu/pci-0000:01:00.0", ComponentIds.GpuByPci(new PciAddress(0, 1, 0, 0)).Value);
        Assert.Equal("gpu/pci-abcd:ff:1f.7", ComponentIds.GpuByPci(new PciAddress(0xABCD, 0xFF, 0x1F, 7)).Value);
        Assert.Equal("0000:0a:00.1", new PciAddress(0, 10, 0, 1).ToString());
    }

    [Fact]
    public void Sensor_id_create_joins_component_and_key()
    {
        Assert.Equal("cpu/utilization", SensorId.Create(ComponentIds.Cpu, "utilization").Value);
        Assert.Equal("cpu/0/core/3/utilization",
            SensorId.Create(ComponentIds.CpuPackage(0), "core/3/utilization").Value);
        Assert.Equal(new SensorId("cpu/utilization"), SensorId.Create(ComponentIds.Cpu, "utilization"));
        Assert.Equal("cpu/utilization", SensorId.Create(ComponentIds.Cpu, "utilization").ToString());
        Assert.ThrowsAny<ArgumentException>(() => SensorId.Create(ComponentIds.Cpu, " "));
        Assert.ThrowsAny<ArgumentException>(() => SensorId.Create(ComponentIds.Cpu, null!));
    }

    [Fact]
    public void Ids_reject_empty_values_and_compare_by_value()
    {
        Assert.ThrowsAny<ArgumentException>(() => new SensorId(""));
        Assert.ThrowsAny<ArgumentException>(() => new ComponentId(" "));
        Assert.ThrowsAny<ArgumentException>(() => new ComponentId(null!));
        Assert.Equal(new ComponentId("cpu"), ComponentIds.Cpu);
        Assert.Equal("cpu", ComponentIds.Cpu.ToString());
        Assert.NotEqual(new SensorId("a"), new SensorId("A"));
    }

    [Fact]
    public void Every_sensor_kind_has_a_unit()
    {
        foreach (var kind in Enum.GetValues<SensorKind>())
        {
            _ = kind.GetUnit();
        }

        Assert.Equal(SensorUnit.Percent, SensorKind.Utilization.GetUnit());
        Assert.Equal(SensorUnit.Celsius, SensorKind.Temperature.GetUnit());
        Assert.Equal(SensorUnit.Hertz, SensorKind.Clock.GetUnit());
        Assert.Equal(SensorUnit.Watt, SensorKind.Power.GetUnit());
        Assert.Equal(SensorUnit.Volt, SensorKind.Voltage.GetUnit());
        Assert.Equal(SensorUnit.Ampere, SensorKind.Current.GetUnit());
        Assert.Equal(SensorUnit.RevolutionsPerMinute, SensorKind.FanSpeed.GetUnit());
        Assert.Equal(SensorUnit.Percent, SensorKind.FanControl.GetUnit());
        Assert.Equal(SensorUnit.Byte, SensorKind.Data.GetUnit());
        Assert.Equal(SensorUnit.BytePerSecond, SensorKind.DataRate.GetUnit());
        Assert.Equal(SensorUnit.Joule, SensorKind.Energy.GetUnit());
        Assert.Equal(SensorUnit.Percent, SensorKind.Level.GetUnit());
        Assert.Equal(SensorUnit.Percent, SensorKind.Pressure.GetUnit());
        Assert.Equal(SensorUnit.Second, SensorKind.Duration.GetUnit());
        Assert.Equal(SensorUnit.Count, SensorKind.Count.GetUnit());
        Assert.Equal(SensorUnit.PerSecond, SensorKind.Rate.GetUnit());
        Assert.Equal(Enum.GetValues<SensorUnit>().Order(),
            Enum.GetValues<SensorKind>().Select(k => k.GetUnit()).Distinct().Order());
        Assert.Throws<ArgumentOutOfRangeException>(() => ((SensorKind)200).GetUnit());
    }

    [Fact]
    public void Persisted_enum_values_do_not_change()
    {
        // Append-only (AGENTS.md): renumbering would corrupt stored history and settings.
        Assert.Equal(15, (int)SensorKind.Rate);
        Assert.Equal(14, (int)ComponentKind.Other);
        Assert.Equal(1, (int)SensorRole.CpuTotalUtilization);
        Assert.Equal(27, (int)SensorRole.MemoryUtilization);
        Assert.Equal(44, (int)SensorRole.DiskActiveTime);
        Assert.Equal(63, (int)SensorRole.NetworkSendRate);
        Assert.Equal(86, (int)SensorRole.GpuFanSpeed);
        Assert.Equal(102, (int)SensorRole.BatteryTimeRemaining);
    }
}

public sealed class ProviderRegistrationTests
{
    [Fact]
    public void Handles_are_sequential_and_valid()
    {
        var registration = new ProviderRegistration();

        var first = registration.AddSensor(Info("a", "x"));
        var second = registration.AddSensor(Info("a", "y"));

        Assert.True(first.IsValid);
        Assert.Equal(0, first.Slot);
        Assert.Equal(1, second.Slot);
        Assert.Equal(["a/x", "a/y"], registration.Sensors.Select(s => s.Id.Value));
    }

    [Fact]
    public void Invalid_declarations_are_rejected()
    {
        var registration = new ProviderRegistration();

        Assert.ThrowsAny<ArgumentException>(() => registration.AddSensor(Info("a", "x", name: " ")));
        Assert.ThrowsAny<ArgumentException>(() => registration.AddSensor(Info("a", " ")));
        Assert.ThrowsAny<ArgumentException>(() => registration.AddSensor(
            new SensorInfo(default, "x", "X", SensorKind.Count)));
        Assert.Throws<ArgumentOutOfRangeException>(() => registration.AddSensor(Info("a", "x", (SensorKind)99)));
        Assert.ThrowsAny<ArgumentException>(() => registration.AddComponent(
            new ComponentInfo(new ComponentId("a"), ComponentKind.Other, "")));
        Assert.ThrowsAny<ArgumentException>(() => registration.AddComponent(
            new ComponentInfo(default, ComponentKind.Other, "A")));
        Assert.Empty(registration.Sensors);
        Assert.Empty(registration.Components);
    }

    [Fact]
    public void Duplicate_ids_are_rejected()
    {
        var registration = new ProviderRegistration();
        registration.AddSensor(Info("a", "x"));

        var exception = Assert.Throws<ArgumentException>(() => registration.AddSensor(Info("a", "x", name: "Other")));
        Assert.Contains("'a/x' was declared twice", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sealed_registration_rejects_declarations()
    {
        var registration = new ProviderRegistration();
        registration.Seal();

        Assert.Throws<InvalidOperationException>(() => registration.AddSensor(Info("a", "x")));
        Assert.Throws<InvalidOperationException>(() => registration.AddComponent(
            new ComponentInfo(new ComponentId("a"), ComponentKind.Other, "A")));
        Assert.Throws<InvalidOperationException>(() => ProviderRegistration.Empty.AddSensor(Info("a", "x")));
    }
}
