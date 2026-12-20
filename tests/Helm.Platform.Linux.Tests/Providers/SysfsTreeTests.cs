using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux.Tests.Providers;

/// <summary>
/// Builds sysfs-shaped trees with the real relative symlinks (class entries pointing into /sys/devices, device
/// links pointing up the tree) and drives the providers with the production link resolver. Linux only: the fixture
/// checkout cannot hold symlinks.
/// </summary>
public sealed class SysfsTreeTests
{
    private const string Pci = "devices/pci0000:00";
    private const string GpuDevice = Pci + "/0000:00:01.1/0000:01:00.0/0000:02:00.0/0000:03:00.0";

    [LinuxFact]
    public void Device_links_resolve_through_class_symlinks()
    {
        using var tree = BuildDesktop();
        var link = Path.Combine(tree.Root, "sys/class/hwmon/hwmon5/device");

        // The link is relative to the real hwmon directory below the device, not to sys/class/hwmon.
        Assert.Equal(Path.Combine(tree.Root, "sys", GpuDevice), SysfsLinks.Resolve(link));
        Assert.Equal(Path.Combine(tree.Root, "sys", GpuDevice, "hwmon", "hwmon5"),
            SysfsLinks.Canonicalize(Path.Combine(tree.Root, "sys/class/hwmon/hwmon5")));
        Assert.Null(SysfsLinks.Resolve(Path.Combine(tree.Root, "sys/class/hwmon/hwmon9/device")));
    }

    [LinuxFact]
    public void Hwmon_chips_map_to_components_through_real_symlinks()
    {
        using var tree = BuildDesktop();
        using var run = ProviderRun.Hwmon(tree.Options);
        run.Sample();

        Assert.Equal(45.25, run.Value("cpu/0/temp/tctl"), 6);
        Assert.Equal(SensorRole.CpuPackageTemperature, run.Sensor("cpu/0/temp/tctl").Role);
        Assert.Equal(52.0, run.Value("gpu/pci-0000:03:00.0/temp/edge"), 6);
        Assert.Equal(SensorRole.GpuTemperature, run.Sensor("gpu/pci-0000:03:00.0/temp/edge").Role);
        Assert.Equal(45.0, run.Value("gpu/pci-0000:03:00.0/power/ppt"), 6);
        Assert.Equal(38.85, run.Value("storage/nvme0n1/temp/composite"), 6);
        Assert.Equal(SensorRole.DiskTemperature, run.Sensor("storage/nvme0n1/temp/composite").Role);
        // The second controller uses native multipath: its namespace entry is nvme1c1n1, the disk nvme1n1.
        Assert.Equal(35.0, run.Value("storage/nvme1n1/temp/composite"), 6);
        Assert.Equal(33.0, run.Value("mainboard/nct6798/temp/systin"), 6);
        Assert.Equal(1015.0, run.Value("mainboard/nct6798/fan/2"), 6);
        Assert.Equal("nct6775.656", run.Component("mainboard/nct6798").Properties["device"]);
        Assert.Equal("Samsung SSD 990 PRO 2TB", run.Component("storage/nvme0n1").Properties["model"]);
    }

    [LinuxFact]
    public void Two_k10temp_nodes_are_ordered_by_pci_address()
    {
        using var tree = new TempTree();
        // Two sockets (Zen 2 and later have one data fabric node per socket).
        tree.Write("sys/devices/system/cpu/present", "0-1\n");
        tree.Write("sys/devices/system/cpu/cpu0/topology/physical_package_id", "0\n");
        tree.Write("sys/devices/system/cpu/cpu1/topology/physical_package_id", "1\n");
        // hwmon numbers deliberately in the opposite order of the PCI addresses.
        AddChip(tree, "hwmon0", Pci + "/0000:00:19.3", "k10temp", ("temp1_input", "60000"), ("temp1_label", "Tctl"));
        AddChip(tree, "hwmon1", Pci + "/0000:00:18.3", "k10temp", ("temp1_input", "50000"), ("temp1_label", "Tctl"));
        using var run = new ProviderRun(new HwmonProvider(tree.Options));
        run.Sample();

        Assert.Equal(50.0, run.Value("cpu/0/temp/tctl"), 6);
        Assert.Equal(60.0, run.Value("cpu/1/temp/tctl"), 6);
    }

    [LinuxFact]
    public void Drm_gpu_is_keyed_by_the_resolved_pci_address_and_driver()
    {
        using var tree = BuildDesktop();
        using var run = new ProviderRun(new DrmGpuProvider(tree.Options));
        run.Sample();

        Assert.Equal(12.0, run.Value("gpu/pci-0000:03:00.0/utilization"), 9);
        Assert.Equal(1.9e9, run.Value("gpu/pci-0000:03:00.0/clock/core"), 3);
        var gpu = run.Component("gpu/pci-0000:03:00.0");
        Assert.Equal("amdgpu", gpu.Properties["driver"]);
        Assert.Equal("AMD GPU", gpu.Name);
        Assert.Equal(6, run.Catalog.Sensors.Count);
    }

    [LinuxFact]
    public void Power_supply_entries_behind_class_symlinks_are_found()
    {
        using var tree = new TempTree();
        var battery = "devices/LNXSYSTM:00/LNXSYBUS:00/PNP0A08:00/device:1f/PNP0C09:00/PNP0C0A:00/power_supply/BAT0";
        foreach (var (name, value) in new[]
                 {
                     ("type", "Battery"), ("status", "Discharging"), ("capacity", "64"), ("power_now", "7000000"),
                     ("energy_now", "35000000"), ("energy_full", "50000000"),
                 })
        {
            tree.Write($"sys/{battery}/{name}", value + "\n");
        }

        tree.Link("sys/class/power_supply/BAT0", "../../" + battery);
        using var run = new ProviderRun(new BatteryProvider(tree.Options));
        run.Sample();

        Assert.Equal(64.0, run.Value("battery/bat0/level"), 9);
        Assert.Equal(-7.0, run.Value("battery/bat0/power"), 9);
        Assert.Equal(5.0 * 3600, run.Value("battery/bat0/time-remaining"), 6);
    }

    [LinuxFact]
    public void Registration_creates_every_supported_provider()
    {
        using var tree = BuildDesktop();
        using var services = PlatformBuilder.Build(new ProvidersOnlyBackend(tree.Options));
        var providers = services.CreateSensorProviders();
        try
        {
            Assert.Equal(["linux.hwmon", "linux.hwmon.storage", "linux.psi", "linux.power_supply", "linux.drm"],
                providers.Select(p => p.Name));
            Assert.Empty(services.Diagnostics);
        }
        finally
        {
            foreach (var provider in providers)
            {
                provider.Dispose();
            }
        }
    }

    [LinuxFact]
    public void Hid_cooler_ids_survive_a_replug_that_changes_the_hid_instance()
    {
        const string usb = "devices/pci0000:00/0000:00:14.0/usb3/3-2/3-2:1.0";
        using var before = new TempTree();
        AddChip(before, "hwmon9", usb + "/0003:1E71:2007.0005", "nzxt-kraken3", ("temp1_input", "31000"));
        AddChip(before, "hwmon10", "devices/pci0000:00/0000:00:14.0/usb3/3-4/3-4:1.0/0003:1E71:2007.0006",
            "nzxt-kraken3", ("temp1_input", "33000"));
        using var after = new TempTree();
        AddChip(after, "hwmon3", usb + "/0003:1E71:2007.000B", "nzxt-kraken3", ("temp1_input", "31000"));
        AddChip(after, "hwmon4", "devices/pci0000:00/0000:00:14.0/usb3/3-4/3-4:1.0/0003:1E71:2007.000C",
            "nzxt-kraken3", ("temp1_input", "33000"));

        using var first = new ProviderRun(new HwmonProvider(before.Options));
        using var second = new ProviderRun(new HwmonProvider(after.Options));
        first.Sample();
        second.Sample();

        Assert.Equal(31.0, first.Value("hwmon/nzxt-kraken3-3-2:1.0/temp/1"), 6);
        Assert.Equal(31.0, second.Value("hwmon/nzxt-kraken3-3-2:1.0/temp/1"), 6);
        Assert.Equal(33.0, second.Value("hwmon/nzxt-kraken3-3-4:1.0/temp/1"), 6);
        Assert.Equal(first.Catalog.Sensors.Select(s => s.Id.Value).Order(StringComparer.Ordinal),
            second.Catalog.Sensors.Select(s => s.Id.Value).Order(StringComparer.Ordinal));
    }

    private static TempTree BuildDesktop()
    {
        var tree = new TempTree();
        tree.Write("proc/cpuinfo", "processor\t: 0\nmodel name\t: AMD Ryzen 9 9950X3D 16-Core Processor\n\n");
        tree.Write("proc/pressure/cpu", "some avg10=0.00 avg60=0.00 avg300=0.00 total=10\n");
        tree.Write("proc/pressure/memory", "some avg10=0.00 avg60=0.00 avg300=0.00 total=0\n" +
            "full avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");
        tree.Write("proc/pressure/io", "some avg10=0.00 avg60=0.00 avg300=0.00 total=5\n" +
            "full avg10=0.00 avg60=0.00 avg300=0.00 total=3\n");

        AddChip(tree, "hwmon2", Pci + "/0000:00:18.3", "k10temp", ("temp1_input", "45250"), ("temp1_label", "Tctl"),
            ("temp3_input", "41000"), ("temp3_label", "Tccd1"));

        tree.Write($"sys/{GpuDevice}/vendor", "0x1002\n");
        tree.Write($"sys/{GpuDevice}/device", "0x744c\n");
        tree.Write($"sys/{GpuDevice}/power/runtime_status", "active\n");
        tree.Directory("sys/bus/pci/drivers/amdgpu");
        tree.Link($"sys/{GpuDevice}/driver", "../../../../../../bus/pci/drivers/amdgpu");
        AddChip(tree, "hwmon5", GpuDevice, "amdgpu", ("temp1_input", "52000"), ("temp1_label", "edge"),
            ("power1_average", "45000000"), ("power1_label", "PPT"), ("fan1_input", "1180"), ("pwm1", "102"));
        tree.Write($"sys/{GpuDevice}/gpu_busy_percent", "12\n");
        tree.Write($"sys/{GpuDevice}/mem_info_vram_used", "1073741824\n");
        tree.Write($"sys/{GpuDevice}/mem_info_vram_total", "17163091968\n");
        tree.Write($"sys/{GpuDevice}/mem_busy_percent", "3\n");
        tree.Write($"sys/{GpuDevice}/pp_dpm_sclk", "0: 500Mhz \n1: 1900Mhz *\n2: 2482Mhz \n");
        tree.Write($"sys/{GpuDevice}/pp_dpm_mclk", "0: 96Mhz \n3: 1249Mhz *\n");
        tree.Directory($"sys/{GpuDevice}/drm/card1");
        tree.Link($"sys/{GpuDevice}/drm/card1/device", "../../../0000:03:00.0");
        tree.Link("sys/class/drm/card1", $"../../{GpuDevice}/drm/card1");
        tree.Directory($"sys/{GpuDevice}/drm/card1/card1-DP-1");
        tree.Link("sys/class/drm/card1-DP-1", $"../../{GpuDevice}/drm/card1/card1-DP-1");

        var nvme0 = Pci + "/0000:00:01.2/0000:04:00.0/nvme/nvme0";
        tree.Write($"sys/{nvme0}/model", "Samsung SSD 990 PRO 2TB                 \n");
        tree.Write($"sys/{nvme0}/nvme0n1/size", "3907029168\n");
        AddChip(tree, "hwmon1", nvme0, "nvme", ("temp1_input", "38850"), ("temp1_label", "Composite"));

        var nvme1 = Pci + "/0000:00:01.3/0000:05:00.0/nvme/nvme1";
        tree.Write($"sys/{nvme1}/nvme1c1n1/size", "1000215216\n");
        AddChip(tree, "hwmon7", nvme1, "nvme", ("temp1_input", "35000"), ("temp1_label", "Composite"));

        AddChip(tree, "hwmon3", "devices/platform/nct6775.656", "nct6798", ("temp1_input", "33000"),
            ("temp1_label", "SYSTIN"), ("fan2_input", "1015"));
        return tree;
    }

    /// <summary>
    /// Creates a chip as the kernel lays it out: the hwmon directory below its device, a relative <c>device</c>
    /// link back up, and a <c>class/hwmon</c> link to it.
    /// </summary>
    private static void AddChip(TempTree tree, string hwmon, string device, string name,
        params (string File, string Value)[] attributes)
    {
        var directory = $"sys/{device}/hwmon/{hwmon}";
        tree.Write($"{directory}/name", name + "\n");
        foreach (var (file, value) in attributes)
        {
            tree.Write($"{directory}/{file}", value + "\n");
        }

        tree.Link($"{directory}/device", "../../../" + SysfsLinks.LastSegment(device));
        tree.Link($"sys/class/hwmon/{hwmon}", $"../../{directory["sys/".Length..]}");
    }
}
