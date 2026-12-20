using Helm.Core.Sensors;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux.Tests.Providers;

public sealed class HwmonProviderTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Gpu = "gpu/pci-0000:03:00.0";

    private static ProviderRun Desktop() =>
        ProviderRun.Hwmon(Fixtures.Options("desktop"), Fixtures.Resolver(Fixtures.DesktopLinks));

    [Fact]
    public void K10temp_attaches_to_the_cpu_package_with_one_package_temperature()
    {
        using var run = Desktop();
        run.Sample();

        Assert.Equal(45.25, run.Value("cpu/0/temp/tctl"), 6);
        Assert.Equal(41.0, run.Value("cpu/0/temp/tccd1"), 6);
        Assert.Equal(43.125, run.Value("cpu/0/temp/tccd2"), 6);
        Assert.Equal(SensorRole.CpuPackageTemperature, run.Sensor("cpu/0/temp/tctl").Role);
        Assert.Equal(SensorRole.None, run.Sensor("cpu/0/temp/tccd1").Role);
        Assert.Single(run.Catalog.FindAll(SensorRole.CpuPackageTemperature));
        Assert.Equal("Tctl", run.Sensor("cpu/0/temp/tctl").Name);
        Assert.Equal(SensorKind.Temperature, run.Sensor("cpu/0/temp/tctl").Kind);

        var package = run.Component("cpu/0");
        Assert.Equal(ComponentKind.CpuPackage, package.Kind);
        // Reference declaration only: the CPU source names the package when it runs too.
        Assert.Equal("CPU package 0", package.Name);
        Assert.Equal(ComponentIds.Cpu, package.Parent);
        Assert.Equal(ComponentKind.Cpu, run.Component("cpu").Kind);
    }

    [Fact]
    public void Tdie_is_preferred_over_tctl()
    {
        using var tree = new TempTree();
        tree.Write("sys/class/hwmon/hwmon0/name", "k10temp\n");
        tree.Write("sys/class/hwmon/hwmon0/temp1_input", "70000\n");
        tree.Write("sys/class/hwmon/hwmon0/temp1_label", "Tctl\n");
        tree.Write("sys/class/hwmon/hwmon0/temp2_input", "50000\n");
        tree.Write("sys/class/hwmon/hwmon0/temp2_label", "Tdie\n");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, _ => null));
        run.Sample();

        Assert.Equal(SensorRole.CpuPackageTemperature, run.Sensor("cpu/0/temp/tdie").Role);
        Assert.Equal(SensorRole.None, run.Sensor("cpu/0/temp/tctl").Role);
        Assert.Equal(50.0, run.Snapshot(SensorRole.CpuPackageTemperature), 6);
    }

    [Fact]
    public void Zen1_dies_of_one_package_stay_on_that_package()
    {
        // Threadripper 1950X: one socket, two dies, one k10temp per die (00:18.3 and 00:19.3).
        using var tree = new TempTree();
        tree.Write("sys/devices/system/cpu/present", "0-1\n");
        tree.Write("sys/devices/system/cpu/cpu0/topology/physical_package_id", "0\n");
        tree.Write("sys/devices/system/cpu/cpu1/topology/physical_package_id", "0\n");
        AddK10temp(tree, "hwmon0", "50000");
        AddK10temp(tree, "hwmon1", "52000");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(new Dictionary<string, string>
        {
            ["hwmon/hwmon0/device"] = "/sys/devices/pci0000:00/0000:00:18.3",
            ["hwmon/hwmon1/device"] = "/sys/devices/pci0000:00/0000:00:19.3",
        })));
        run.Sample();

        Assert.Equal(["cpu", "cpu/0"], CpuComponents(run));
        Assert.Equal(50.0, run.Value("cpu/0/temp/tctl"), 6);
        Assert.Equal(52.0, run.Value("cpu/0/temp/tctl-die1"), 6);
        Assert.Equal("Tctl (die 1)", run.Sensor("cpu/0/temp/tctl-die1").Name);
        Assert.Equal(SensorRole.CpuPackageTemperature, run.Sensor("cpu/0/temp/tctl").Role);
        Assert.Single(run.Catalog.FindAll(SensorRole.CpuPackageTemperature));
    }

    [Fact]
    public void Nodes_of_a_two_socket_machine_map_to_their_packages()
    {
        // EPYC 7601 x2: eight dies, four per socket, numbered socket by socket.
        using var tree = new TempTree();
        tree.Write("sys/devices/system/cpu/present", "0-1\n");
        tree.Write("sys/devices/system/cpu/cpu0/topology/physical_package_id", "0\n");
        tree.Write("sys/devices/system/cpu/cpu1/topology/physical_package_id", "1\n");
        var links = new Dictionary<string, string>();
        for (var node = 0; node < 8; node++)
        {
            AddK10temp(tree, $"hwmon{node}", (40000 + (node * 1000)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            links[$"hwmon/hwmon{node}/device"] = $"/sys/devices/pci0000:00/0000:00:{0x18 + node:x2}.3";
        }

        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(links)));
        run.Sample();

        Assert.Equal(["cpu", "cpu/0", "cpu/1"], CpuComponents(run));
        Assert.Equal(40.0, run.Value("cpu/0/temp/tctl"), 6);
        Assert.Equal(43.0, run.Value("cpu/0/temp/tctl-die3"), 6);
        Assert.Equal(44.0, run.Value("cpu/1/temp/tctl"), 6);
        Assert.Equal(47.0, run.Value("cpu/1/temp/tctl-die3"), 6);
        Assert.Equal(2, run.Catalog.FindAll(SensorRole.CpuPackageTemperature).Count);
    }

    [Fact]
    public void Amdgpu_attaches_to_the_gpu_by_pci_address_with_roles_and_units()
    {
        using var run = Desktop();
        run.Sample();

        Assert.Equal(52.0, run.Value($"{Gpu}/temp/edge"), 6);
        Assert.Equal(61.0, run.Value($"{Gpu}/temp/junction"), 6);
        Assert.Equal(1180.0, run.Value($"{Gpu}/fan/1"), 6);
        Assert.Equal(40.0, run.Value($"{Gpu}/pwm/1"), 6);
        Assert.Equal(45.0, run.Value($"{Gpu}/power/ppt"), 6);
        Assert.Equal(0.85, run.Value($"{Gpu}/voltage/vddgfx"), 6);
        Assert.Equal(1.0, run.Value($"{Gpu}/voltage/vddnb"), 6);

        Assert.Equal(SensorRole.GpuTemperature, run.Sensor($"{Gpu}/temp/edge").Role);
        Assert.Equal(SensorRole.None, run.Sensor($"{Gpu}/temp/junction").Role);
        Assert.Equal(SensorRole.GpuFanSpeed, run.Sensor($"{Gpu}/fan/1").Role);
        Assert.Equal(SensorRole.GpuPower, run.Sensor($"{Gpu}/power/ppt").Role);
        Assert.Equal(SensorKind.FanControl, run.Sensor($"{Gpu}/pwm/1").Kind);
        Assert.Equal(SensorKind.FanSpeed, run.Sensor($"{Gpu}/fan/1").Kind);
        Assert.Equal(SensorKind.Power, run.Sensor($"{Gpu}/power/ppt").Kind);
        Assert.Equal(SensorKind.Voltage, run.Sensor($"{Gpu}/voltage/vddgfx").Kind);
        Assert.DoesNotContain(run.Catalog.GetSensors(new ComponentId(Gpu)), s => s.Id.Value.Contains("freq"));

        var gpu = run.Component(Gpu);
        Assert.Equal(ComponentKind.Gpu, gpu.Kind);
        Assert.Equal("AMD GPU", gpu.Name);
        Assert.Equal("0000:03:00.0", gpu.Properties[ComponentProperties.PciAddress]);
        Assert.Equal("1002", gpu.Properties[ComponentProperties.PciVendorId]);
        Assert.Equal("744c", gpu.Properties[ComponentProperties.PciDeviceId]);
        Assert.Equal("AMD", gpu.Properties[ComponentProperties.Vendor]);
        Assert.Equal("amdgpu", gpu.Properties[ComponentProperties.Driver]);
        Assert.True(gpu.TryGetPciAddress(out var address));
        Assert.Equal(new PciAddress(0, 3, 0, 0), address);
        Assert.Equal(ComponentIds.System, gpu.Parent);
    }

    [Fact]
    public void Apu_power_is_socket_power_and_gets_no_gpu_power_role()
    {
        // Ryzen iGPU: amdgpu answers power1 from the SMU's socket power (CPU cores included) and hides power1_cap.
        using var tree = new TempTree();
        tree.Write("sys/class/hwmon/hwmon3/name", "amdgpu\n");
        tree.Write("sys/class/hwmon/hwmon3/temp1_input", "45000\n");
        tree.Write("sys/class/hwmon/hwmon3/temp1_label", "edge\n");
        tree.Write("sys/class/hwmon/hwmon3/power1_input", "38000000\n");
        tree.Write("sys/class/hwmon/hwmon3/power1_label", "PPT\n");
        tree.Write("sys/class/hwmon/hwmon3/device/vendor", "0x1002\n");
        tree.Write("sys/class/hwmon/hwmon3/device/device", "0x13c0\n");
        const string apu = "gpu/pci-0000:7c:00.0";
        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(new Dictionary<string, string>
        {
            ["hwmon/hwmon3/device"] = "/sys/devices/pci0000:00/0000:00:08.1/0000:7c:00.0",
        })));
        run.Sample();

        Assert.Equal(38.0, run.Value($"{apu}/power/ppt"), 6);
        Assert.Equal(SensorKind.Power, run.Sensor($"{apu}/power/ppt").Kind);
        Assert.Equal(SensorRole.None, run.Sensor($"{apu}/power/ppt").Role);
        Assert.Empty(run.Catalog.FindAll(SensorRole.GpuPower));
        Assert.Equal(SensorRole.GpuTemperature, run.Sensor($"{apu}/temp/edge").Role);
    }

    [Fact]
    public void Nvme_temperature_attaches_to_the_namespace_disk()
    {
        using var run = Desktop();
        run.Sample();

        var composite = run.Sensor("storage/nvme0n1/temp/composite");
        Assert.Equal(38.85, run.Value("storage/nvme0n1/temp/composite"), 6);
        Assert.Equal(42.85, run.Value("storage/nvme0n1/temp/sensor_1"), 6);
        Assert.Equal(SensorRole.DiskTemperature, composite.Role);
        Assert.Equal(SensorCost.Medium, composite.Cost);
        Assert.Equal("Composite", composite.Name);
        Assert.Equal("Sensor 1", run.Sensor("storage/nvme0n1/temp/sensor_1").Name);

        var disk = run.Component("storage/nvme0n1");
        Assert.Equal(ComponentKind.Disk, disk.Kind);
        Assert.Equal("nvme0n1", disk.Name);
        Assert.Equal(ComponentIds.Storage, disk.Parent);
        Assert.Equal("Samsung SSD 990 PRO 2TB", disk.Properties[ComponentProperties.Model]);
        Assert.Equal("nvme0n1", disk.Properties[ComponentProperties.Key]);
        Assert.Equal(ComponentKind.Storage, run.Component("storage").Kind);
    }

    [Fact]
    public void Nvme_temperature_merges_with_the_disk_source_on_the_stable_disk_id()
    {
        using var tree = new TempTree("desktop");
        tree.Write("proc/diskstats", " 259       0 nvme0n1 1000 10 2048 500 2000 20 4096 700 0 1234 1500\n");
        tree.Write("sys/block/nvme0n1/size", "3907029168\n");
        tree.Write("sys/block/nvme0n1/wwid", "eui.0025385b71b0dead\n");
        tree.Write("sys/block/nvme0n1/device/model", "Samsung SSD 990 PRO 2TB\n");
        using var disks = Helm.Platform.Linux.Sources.LinuxDiskSource.TryCreate(tree.Options);
        Assert.NotNull(disks);
        using var run = new ProviderRun([
            new HwmonProvider(tree.Options, Fixtures.Resolver(Fixtures.DesktopLinks), HwmonChipSet.Storage),
            new Helm.Core.Sensors.Standard.DiskSensorProvider(disks),
        ]);
        run.Sample();

        const string disk = "storage/eui.0025385b71b0dead";
        Assert.Equal(38.85, run.Value($"{disk}/temp/composite"), 6);
        Assert.Equal(SensorRole.DiskReadRate, run.Sensor($"{disk}/read").Role);
        var component = run.Component(disk);
        Assert.Equal("nvme0n1", component.Name);
        Assert.Equal("eui.0025385b71b0dead", component.Properties[ComponentProperties.Key]);
        Assert.False(run.Catalog.TryGetComponent(new ComponentId("storage/nvme0n1"), out _));
    }

    [Fact]
    public void Disk_temperature_chips_run_in_the_slow_storage_provider()
    {
        // Every NVMe temperature read is an admin command (Get Log Page), so disk chips are read every 10 s at most.
        using var tree = new TempTree("desktop");
        using var run = ProviderRun.Hwmon(tree.Options, Fixtures.Resolver(Fixtures.DesktopLinks));
        run.Sample();

        var statuses = run.Sampler.GetProviderStatuses();
        Assert.Equal(["linux.hwmon", "linux.hwmon.storage"], statuses.Select(s => s.Name));
        using (var storage = new HwmonProvider(tree.Options, set: HwmonChipSet.Storage))
        using (var general = new HwmonProvider(tree.Options))
        {
            Assert.Equal(TimeSpan.FromSeconds(10), storage.MinimumInterval);
            Assert.Equal(TimeSpan.Zero, general.MinimumInterval);
        }

        Assert.All(run.Catalog.Sensors.Where(s => s.Id.Value.StartsWith("storage/", StringComparison.Ordinal)),
            s => Assert.StartsWith("storage/", s.Component.Value, StringComparison.Ordinal));
        Assert.Equal(3, statuses[1].SensorCount); // nvme composite + sensor 1, drivetemp

        tree.Write("sys/class/hwmon/hwmon1/temp1_input", "50000\n");
        tree.Write("sys/class/hwmon/hwmon2/temp1_input", "60000\n");
        run.Sample(TimeSpan.FromSeconds(1));
        Assert.Equal(38.85, run.Value("storage/nvme0n1/temp/composite"), 6);
        Assert.Equal(60.0, run.Value("cpu/0/temp/tctl"), 6);

        run.Sample(TimeSpan.FromSeconds(9));
        Assert.Equal(50.0, run.Value("storage/nvme0n1/temp/composite"), 6);
    }

    [Fact]
    public void Superio_chip_is_a_mainboard_and_skips_disabled_faulted_and_unreadable_channels()
    {
        using var run = Desktop();
        run.Sample();
        const string board = "mainboard/nct6798";

        Assert.Equal(ComponentKind.Mainboard, run.Component(board).Kind);
        Assert.Equal(33.0, run.Value($"{board}/temp/systin"), 6);
        Assert.Equal(40.0, run.Value($"{board}/temp/cputin"), 6);
        Assert.Equal(1.032, run.Value($"{board}/voltage/0"), 6);
        Assert.Equal("Voltage 0", run.Sensor($"{board}/voltage/0").Name);
        Assert.Equal(1015.0, run.Value($"{board}/fan/2"), 6);
        Assert.Equal(0.0, run.Value($"{board}/fan/3"), 6);
        Assert.Equal(128 * 100.0 / 255, run.Value($"{board}/pwm/2"), 6);

        var ids = run.Catalog.GetSensors(new ComponentId(board)).Select(s => s.Id.Value).ToList();
        Assert.DoesNotContain($"{board}/temp/peci_agent_0", ids); // temp7_enable = 0
        Assert.DoesNotContain($"{board}/temp/auxtin3", ids); // temp8_fault = 1
        Assert.DoesNotContain($"{board}/temp/auxtin4", ids); // value does not parse
        Assert.All(ids, id => Assert.DoesNotContain("intrusion", id, StringComparison.Ordinal));
        Assert.Equal(7, ids.Count);

        // The one that exists but does not read is explained; disabled and faulted ones are not hardware.
        var diagnostic = Assert.Single(run.Diagnostics("linux.hwmon"));
        Assert.Contains("nct6798", diagnostic, StringComparison.Ordinal);
        Assert.Contains("temp9_input", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Acpitz_is_a_thermal_zone()
    {
        using var run = Desktop();
        run.Sample();

        var zone = run.Component("thermal/acpitz-0");
        Assert.Equal(ComponentKind.ThermalZone, zone.Kind);
        Assert.Equal(16.8, run.Value("thermal/acpitz-0/temp/1"), 6);
        Assert.Equal("Temperature 1", run.Sensor("thermal/acpitz-0/temp/1").Name);
    }

    [Fact]
    public void Drivetemp_is_on_demand_because_reading_wakes_the_disk()
    {
        using var run = Desktop();
        run.Sample();
        const string id = "storage/sda/temp/1";

        var sensor = run.Sensor(id);
        Assert.Equal(SensorCost.High, sensor.Cost);
        Assert.Equal(SensorRole.DiskTemperature, sensor.Role);
        Assert.True(double.IsNaN(run.Value(id)));
        Assert.Equal("WDC WD40EFRX-68N", run.Component("storage/sda").Properties["model"]);

        using (run.Sampler.Request(new SensorId(id)))
        {
            run.Sample(TimeSpan.FromSeconds(10));
            Assert.Equal(30.0, run.Value(id), 6);
        }
    }

    [Fact]
    public void Chips_with_a_unique_name_are_keyed_by_name_others_by_a_stable_device_key()
    {
        using var run = Desktop();
        run.Sample();

        // Two DIMM sensors on the SMBus of 0000:00:14.0: keyed by that controller and the client address, not by the
        // I2C bus number, which follows adapter probe order.
        Assert.Equal(36.5, run.Value("hwmon/spd5118-0000:00:14.0-0051/temp/1"), 6);
        Assert.Equal(37.25, run.Value("hwmon/spd5118-0000:00:14.0-0053/temp/1"), 6);
        var dimm = run.Component("hwmon/spd5118-0000:00:14.0-0051");
        Assert.Equal(ComponentKind.Other, dimm.Kind);
        Assert.Equal("spd5118-0000:00:14.0-0051", dimm.Properties[ComponentProperties.Key]);
        Assert.Equal("1-0051", dimm.Properties["device"]);
    }

    [Fact]
    public void Hid_chips_are_keyed_without_the_hid_instance_counter()
    {
        // hid-core names devices bus:vendor:product.N with N a global counter: different after every replug or boot.
        static HwmonChip Chip(string device, string path, int ordinal, int count) =>
            new("/sys/class/hwmon/hwmon9", "nzxt-kraken3", "/sys/class/hwmon/hwmon9", "/sys/class/hwmon/hwmon9/device",
                device, ordinal, count, path);

        const string usb = "/sys/devices/pci0000:00/0000:00:14.0/usb3/3-2/3-2:1.0/";
        Assert.Equal("nzxt-kraken3", HwmonChips.Place(Chip("0003:1E71:2007.0005", usb + "0003:1E71:2007.0005", 0, 1)).Key);
        Assert.Equal("nzxt-kraken3", HwmonChips.Place(Chip("0003:1E71:2007.0009", usb + "0003:1E71:2007.0009", 0, 1)).Key);

        // Two identical coolers: told apart by USB port, not by the counter.
        Assert.Equal("nzxt-kraken3-3-2:1.0",
            HwmonChips.Place(Chip("0003:1E71:2007.0005", usb + "0003:1E71:2007.0005", 0, 2)).Key);
        Assert.Equal("nzxt-kraken3-1-4.3:1.0", HwmonChips.Place(Chip("0003:1E71:2007.0007",
            "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-4/1-4.3/1-4.3:1.0/0003:1E71:2007.0007", 1, 2)).Key);
        // Bluetooth HID has no USB port: bus, vendor and product without the counter.
        Assert.Equal("nzxt-kraken3-0005:1E71:2007", HwmonChips.Place(Chip("0005:1E71:2007.000A",
            "/sys/devices/virtual/misc/uhid/0005:1E71:2007.000A", 0, 2)).Key);
    }

    [Fact]
    public void Probe_ordered_device_names_fall_back_to_the_pci_parent()
    {
        static HwmonChip Chip(string name, string device, string path) =>
            new("/sys/class/hwmon/hwmon9", name, "/sys/class/hwmon/hwmon9", "/sys/class/hwmon/hwmon9/device", device,
                0, 2, path);

        Assert.Equal("nvme-0000:04:00.0",
            HwmonChips.Place(Chip("nvme", "nvme1", "/sys/devices/pci0000:00/0000:00:01.2/0000:04:00.0/nvme/nvme1")).Key);
        Assert.Equal("drivetemp-0000:00:17.0", HwmonChips.Place(Chip("drivetemp", "0:0:0:0",
            "/sys/devices/pci0000:00/0000:00:17.0/ata1/host0/target0:0:0/0:0:0:0")).Key);
        // Platform devices carry their I/O address and stay as they are.
        Assert.Equal("nct6798-nct6775.656",
            HwmonChips.Place(Chip("nct6798", "nct6775.656", "/sys/devices/platform/nct6775.656")).Key);
    }

    [Fact]
    public void Old_drivers_with_attributes_under_device_are_read()
    {
        using var run = Desktop();
        run.Sample();

        Assert.Equal(29.0, run.Value("mainboard/it8728/temp/1"), 6);
        Assert.Equal(950.0, run.Value("mainboard/it8728/fan/1"), 6);
    }

    [Fact]
    public void Ids_do_not_depend_on_hwmon_numbering()
    {
        using var first = Desktop();
        var before = first.Sample();
        Assert.DoesNotContain(first.Catalog.Sensors, s => System.Text.RegularExpressions.Regex.IsMatch(s.Id.Value,
            "hwmon[0-9]"));

        // Same hardware after a reboot that probed the drivers in another order and numbered the I2C buses
        // differently.
        using var tree = new TempTree("desktop");
        var hwmon = Path.Combine(tree.Root, "sys", "class", "hwmon");
        var links = new Dictionary<string, string>();
        foreach (var directory in Directory.GetDirectories(hwmon))
        {
            Directory.Move(directory, Path.Combine(hwmon, "hwmon_" + Path.GetFileName(directory)["hwmon".Length..]));
        }

        for (var n = 0; n <= 8; n++)
        {
            var renumbered = 18 - n;
            Directory.Move(Path.Combine(hwmon, $"hwmon_{n}"), Path.Combine(hwmon, $"hwmon{renumbered}"));
            if (Fixtures.DesktopLinks.TryGetValue($"hwmon/hwmon{n}/device", out var target))
            {
                links[$"hwmon/hwmon{renumbered}/device"] = target.Replace("/i2c-1/1-", "/i2c-7/7-",
                    StringComparison.Ordinal);
            }
        }

        using var second = ProviderRun.Hwmon(tree.Options, Fixtures.Resolver(links));
        var after = second.Sample();

        Assert.Equal(first.Catalog.Sensors.Select(s => s.Id.Value).Order(StringComparer.Ordinal),
            second.Catalog.Sensors.Select(s => s.Id.Value).Order(StringComparer.Ordinal));
        foreach (var sensor in first.Catalog.Sensors)
        {
            Assert.Equal(before.Get(sensor.Id).Raw, after.Get(sensor.Id).Raw);
        }
    }

    [Fact]
    public void A_value_that_cannot_be_read_stays_unavailable_and_the_rest_is_written()
    {
        using var tree = new TempTree("desktop");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(Fixtures.DesktopLinks)));
        run.Sample();
        Assert.Equal(45.25, run.Value("cpu/0/temp/tctl"), 6);

        tree.Write("sys/class/hwmon/hwmon2/temp1_input", "garbage\n");
        tree.Write("sys/class/hwmon/hwmon2/temp3_input", "47500\n");
        run.Sample();

        Assert.True(double.IsNaN(run.Value("cpu/0/temp/tctl")));
        Assert.Equal(47.5, run.Value("cpu/0/temp/tccd1"), 6);
        Assert.Equal(ProviderState.Active, run.Sampler.GetProviderStatuses()[0].State);
    }

    [Fact]
    public void A_removed_chip_triggers_rediscovery()
    {
        using var tree = new TempTree("desktop");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(Fixtures.DesktopLinks)));
        run.Sample();
        var version = run.Catalog.Version;
        const string removed = "hwmon/spd5118-0000:00:14.0-0053/temp/1";
        Assert.True(run.Catalog.TryGetSensor(new SensorId(removed), out _));

        // A removed sysfs attribute fails to read (ENODEV); a deleted regular file would still read through the
        // open handle, so empty it first.
        tree.Write("sys/class/hwmon/hwmon7/temp1_input", "");
        Directory.Delete(Path.Combine(tree.Root, "sys", "class", "hwmon", "hwmon7"), recursive: true);
        run.Sample();

        Assert.True(run.Catalog.Version > version);
        Assert.False(run.Catalog.TryGetSensor(new SensorId(removed), out _));
        // The remaining DIMM is now the only spd5118 chip: it keeps its id within this boot only after a restart.
        Assert.Contains(run.Catalog.Sensors, s => s.Id.Value.StartsWith("hwmon/spd5118", StringComparison.Ordinal));
    }

    [Fact]
    public void A_chip_that_appears_later_is_found_at_the_next_rescan()
    {
        // HELM started before the USB cooler's driver bound: no chips at all.
        using var tree = new TempTree();
        tree.Directory("sys/class/hwmon");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, _ => null));
        run.Sample();
        Assert.Empty(run.Catalog.Sensors);
        Assert.Contains(run.Diagnostics("linux.hwmon"),
            d => d.StartsWith("No hardware monitoring chips", StringComparison.Ordinal));

        tree.Write("sys/class/hwmon/hwmon4/name", "nzxt-kraken3\n");
        tree.Write("sys/class/hwmon/hwmon4/temp1_input", "31500\n");
        tree.Write("sys/class/hwmon/hwmon4/temp1_label", "Coolant temp\n");
        tree.Write("sys/class/hwmon/hwmon4/fan1_input", "1850\n");
        run.Sample(TimeSpan.FromSeconds(1));
        Assert.Empty(run.Catalog.Sensors); // Not due yet: rescans are throttled.

        run.Sample(TimeSpan.FromSeconds(4));
        Assert.Equal(31.5, run.Value("hwmon/nzxt-kraken3/temp/coolant_temp"), 6);
        Assert.Equal(1850.0, run.Value("hwmon/nzxt-kraken3/fan/1"), 6);
        Assert.Empty(run.Diagnostics("linux.hwmon"));
    }

    [Fact]
    public void A_chip_replaced_under_the_same_hwmon_number_is_rediscovered()
    {
        // Unplugged and plugged back between two samples: hwmonN is reused, the old handles fail for good (ENODEV).
        using var tree = new TempTree("desktop");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(Fixtures.DesktopLinks)));
        run.Sample();
        const string id = "hwmon/spd5118-0000:00:14.0-0051/temp/1";
        Assert.Equal(36.5, run.Value(id), 6);

        // The old node reads nothing; a new node with the same path holds the new value.
        var attribute = Path.Combine(tree.Root, "sys", "class", "hwmon", "hwmon6", "temp1_input");
        File.WriteAllText(attribute, "");
        File.Delete(attribute);
        File.WriteAllText(attribute, "39000\n");

        for (var i = 0; i < HwmonProvider.FailedSamplesBeforeRescan; i++)
        {
            run.Sample(TimeSpan.FromSeconds(1));
            Assert.True(double.IsNaN(run.Value(id)));
        }

        run.Sample(TimeSpan.FromSeconds(2));
        Assert.Equal(39.0, run.Value(id), 6);
    }

    [Fact]
    public void A_runtime_suspended_gpu_is_not_read()
    {
        using var tree = new TempTree("desktop");
        using var run = new ProviderRun(new HwmonProvider(tree.Options, Fixtures.Resolver(Fixtures.DesktopLinks)));
        run.Sample();
        Assert.Equal(52.0, run.Value($"{Gpu}/temp/edge"), 6);

        tree.Write("sys/class/hwmon/hwmon5/device/power/runtime_status", "suspended\n");
        run.Sample();

        Assert.True(double.IsNaN(run.Value($"{Gpu}/temp/edge")));
        Assert.Equal(45.25, run.Value("cpu/0/temp/tctl"), 6);
    }

    [Fact]
    public void Coretemp_package_label_gets_the_role_on_the_package_from_the_device_name()
    {
        using var run = new ProviderRun(new HwmonProvider(Fixtures.Options("laptop"),
            Fixtures.Resolver(Fixtures.LaptopLinks)));
        run.Sample();

        Assert.Equal(52.0, run.Value("cpu/0/temp/package_id_0"), 6);
        Assert.Equal(SensorRole.CpuPackageTemperature, run.Sensor("cpu/0/temp/package_id_0").Role);
        Assert.Equal(SensorRole.None, run.Sensor("cpu/0/temp/core_0").Role);
        Assert.Equal("CPU package 0", run.Component("cpu/0").Name);

        Assert.Equal(ComponentKind.Mainboard, run.Component("mainboard/thinkpad").Kind);
        Assert.Equal(2900.0, run.Value("mainboard/thinkpad/fan/1"), 6);
        Assert.Equal(100.0, run.Value("mainboard/thinkpad/pwm/1"), 6);
    }

    [Fact]
    public void Warm_samples_allocate_nothing()
    {
        using var run = Desktop();
        for (var i = 0; i < 5; i++)
        {
            run.Sampler.SampleOnce();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            run.Sampler.SampleOnce();
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(45.25, run.Value("cpu/0/temp/tctl"), 6);
    }

    [Fact]
    public void A_rescan_that_finds_no_change_costs_one_small_listing()
    {
        using var run = new ProviderRun(new HwmonProvider(Fixtures.Options("desktop"),
            Fixtures.Resolver(Fixtures.DesktopLinks)));
        run.Sample();
        var version = run.Catalog.Version;
        for (var i = 0; i < 3; i++)
        {
            run.Sample(HwmonProvider.RescanInterval);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        const int rescans = 20;
        for (var i = 0; i < rescans; i++)
        {
            run.Time!.Advance(HwmonProvider.RescanInterval);
            run.Sampler.SampleOnce();
        }

        var perRescan = (GC.GetAllocatedBytesForCurrentThread() - before) / rescans;
        output.WriteLine($"Allocated per rescan: {perRescan} bytes");
        Assert.Equal(version, run.Catalog.Version);
        // The directory enumerator; no string per entry. Measured 152 B on Windows; see the output on Linux.
        Assert.InRange(perRescan, 0, 2048);
    }

    [Fact]
    public void No_hwmon_directory_means_no_sensors_and_a_diagnostic()
    {
        using var tree = new TempTree();
        using var run = ProviderRun.Hwmon(tree.Options);
        run.Sample();
        run.Sample(TimeSpan.FromSeconds(10));

        Assert.Empty(run.Catalog.Sensors);
        Assert.All(run.Sampler.GetProviderStatuses(), s => Assert.Equal(ProviderState.Active, s.State));
        Assert.Single(run.Diagnostics("linux.hwmon"));
        Assert.Empty(run.Diagnostics("linux.hwmon.storage"));
    }

    [Theory]
    [InlineData("temp1_input", "Temperature", 1)]
    [InlineData("temp12_input", "Temperature", 12)]
    [InlineData("fan2_input", "Fan", 2)]
    [InlineData("in0_input", "Voltage", 0)]
    [InlineData("curr1_input", "Current", 1)]
    [InlineData("power1_average", "Power", 1)]
    [InlineData("power2_input", "Power", 2)]
    [InlineData("energy1_input", "Energy", 1)]
    [InlineData("pwm3", "Pwm", 3)]
    public void Attribute_names_are_parsed(string name, string type, int index)
    {
        Assert.True(HwmonChips.TryParseAttributeName(name, out var actualType, out var actualIndex));
        Assert.Equal(Enum.Parse<HwmonChannelType>(type), actualType);
        Assert.Equal(index, actualIndex);
    }

    [Theory]
    [InlineData("temp1_label")]
    [InlineData("temp1_crit")]
    [InlineData("pwm1_enable")]
    [InlineData("power1_cap")]
    [InlineData("intrusion0_alarm")]
    [InlineData("freq1_input")]
    [InlineData("name")]
    [InlineData("temp_input")]
    public void Other_attribute_names_are_ignored(string name) =>
        Assert.False(HwmonChips.TryParseAttributeName(name, out _, out _));

    [Theory]
    [InlineData("nvme0n1", "nvme0n1")]
    [InlineData("nvme1n2", "nvme1n2")]
    [InlineData("nvme0c1n1", "nvme0n1")]
    [InlineData("nvme3c3n10", "nvme3n10")]
    public void Nvme_namespace_entries_map_to_disks(string entry, string disk)
    {
        Assert.True(HwmonChips.TryNvmeDiskName(entry, out var actual));
        Assert.Equal(disk, actual);
    }

    [Theory]
    [InlineData("nvme0")]
    [InlineData("nvme0n")]
    [InlineData("nvme0n1p1")]
    [InlineData("hwmon2")]
    [InlineData("power")]
    public void Other_controller_entries_are_not_disks(string entry) =>
        Assert.False(HwmonChips.TryNvmeDiskName(entry, out _));

    [Fact]
    public void K10temp_nodes_and_coretemp_packages_map_to_packages()
    {
        static HwmonChip Chip(string name, string? device, int ordinal) =>
            new("/sys/class/hwmon/hwmon9", name, "/sys/class/hwmon/hwmon9", "/sys/class/hwmon/hwmon9/device", device,
                ordinal, 2);

        // Two nodes on two sockets (Zen 2+ dual socket), and two dies of one socket (Zen 1 Threadripper).
        Assert.Equal((1, 0), Place(Chip("k10temp", "0000:00:19.3", 1), cpuPackages: 2));
        Assert.Equal((0, 1), Place(Chip("k10temp", "0000:00:19.3", 1), cpuPackages: 1));
        Assert.Equal((0, 1), Place(Chip("k10temp", "0000:00:19.3", 1), cpuPackages: 0));
        Assert.Equal(1, HwmonChips.Place(Chip("coretemp", "coretemp.1", 0)).Package);
        Assert.Equal(HwmonChipClass.Cpu, HwmonChips.Place(Chip("zenpower", "0000:00:18.3", 0)).Class);
        Assert.Equal(new PciAddress(0, 0x0c, 0, 0), HwmonChips.Place(Chip("nouveau", "0000:0c:00.0", 0)).Gpu);
        // A GPU without a PCI parent cannot merge by address: it becomes a generic chip.
        Assert.Equal(HwmonChipClass.Other, HwmonChips.Place(Chip("i915", "simple-framebuffer.0", 0)).Class);
        Assert.Equal("nct6798-nct6775.656", HwmonChips.Place(Chip("nct6798", "nct6775.656", 0)).Key);

        static (int Package, int Die) Place(HwmonChip chip, int cpuPackages) =>
            HwmonChips.Place(chip, cpuPackages) is var p ? (p.Package, p.Die) : default;
    }

    private static IEnumerable<string> CpuComponents(ProviderRun run) => run.Catalog.Components
        .Select(c => c.Id.Value).Where(id => id.StartsWith("cpu", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal);

    private static void AddK10temp(TempTree tree, string hwmon, string millidegrees)
    {
        tree.Write($"sys/class/hwmon/{hwmon}/name", "k10temp\n");
        tree.Write($"sys/class/hwmon/{hwmon}/temp1_input", millidegrees + "\n");
        tree.Write($"sys/class/hwmon/{hwmon}/temp1_label", "Tctl\n");
    }
}

internal static class ProviderRunExtensions
{
    public static double Snapshot(this ProviderRun run, SensorRole role) => run.Sample().Get(role).Raw;
}
