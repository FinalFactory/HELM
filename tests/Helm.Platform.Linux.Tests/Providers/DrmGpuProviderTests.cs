using System.Text;
using Helm.Core.Sensors;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux.Tests.Providers;

public sealed class DrmGpuProviderTests
{
    private const string Gpu = "gpu/pci-0000:03:00.0";

    private static DrmGpuProvider Desktop(LinuxPlatformOptions? options = null) =>
        new(options ?? Fixtures.Options("desktop"), Fixtures.Resolver(Fixtures.DesktopLinks));

    [Fact]
    public void Amdgpu_attributes_become_gpu_sensors()
    {
        using var run = new ProviderRun(Desktop());
        run.Sample();

        Assert.Equal(12.0, run.Value($"{Gpu}/utilization"), 9);
        Assert.Equal(1073741824.0, run.Value($"{Gpu}/memory/used"), 9);
        Assert.Equal(17163091968.0, run.Value($"{Gpu}/memory/total"), 9);
        Assert.Equal(3.0, run.Value($"{Gpu}/memory/utilization"), 9);
        Assert.Equal(1.9e9, run.Value($"{Gpu}/clock/core"), 3);
        Assert.Equal(1.249e9, run.Value($"{Gpu}/clock/memory"), 3);

        Assert.Equal(SensorRole.GpuUtilization, run.Sensor($"{Gpu}/utilization").Role);
        Assert.Equal(SensorRole.GpuMemoryUsed, run.Sensor($"{Gpu}/memory/used").Role);
        Assert.Equal(SensorRole.GpuMemoryTotal, run.Sensor($"{Gpu}/memory/total").Role);
        Assert.Equal(SensorRole.GpuCoreClock, run.Sensor($"{Gpu}/clock/core").Role);
        Assert.Equal(SensorKind.Data, run.Sensor($"{Gpu}/memory/used").Kind);
        Assert.Equal(SensorKind.Clock, run.Sensor($"{Gpu}/clock/core").Kind);

        // Connector entries and render nodes are not GPUs.
        Assert.Equal(6, run.Catalog.Sensors.Count);
        var gpu = run.Component(Gpu);
        Assert.Equal(ComponentKind.Gpu, gpu.Kind);
        Assert.Equal("amdgpu", gpu.Properties[ComponentProperties.Driver]);
        Assert.Equal("0000:03:00.0", gpu.Properties[ComponentProperties.PciAddress]);
        Assert.Equal("1002", gpu.Properties[ComponentProperties.PciVendorId]);
        Assert.Equal("744c", gpu.Properties[ComponentProperties.PciDeviceId]);
        Assert.Empty(run.Diagnostics("linux.drm"));
    }

    [Fact]
    public void Attributes_that_exist_but_fail_are_explained()
    {
        // An APU without dedicated VRAM answers mem_info_vram_* with an error.
        using var tree = new TempTree("desktop");
        tree.Write("sys/class/drm/card1/device/mem_info_vram_used", "");
        using var run = new ProviderRun(Desktop(tree.Options));
        run.Sample();

        Assert.False(run.Catalog.TryGetSensor(new SensorId($"{Gpu}/memory/used"), out _));
        var diagnostic = Assert.Single(run.Diagnostics("linux.drm"));
        Assert.Contains("mem_info_vram_used", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Drm_and_hwmon_sensors_merge_on_one_gpu_component()
    {
        var resolver = Fixtures.Resolver(Fixtures.DesktopLinks);
        using var sampler = new SensorSampler([
            new HwmonProvider(Fixtures.Options("desktop"), resolver),
            new DrmGpuProvider(Fixtures.Options("desktop"), resolver),
        ], timeProvider: new ManualTimeProvider());
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);
        sampler.SampleOnce();
        var snapshot = store.Capture();

        Assert.Single(snapshot.Catalog.Components, c => c.Id.Value == Gpu);
        var gpu = new ComponentId(Gpu);
        Assert.Equal(52.0, snapshot.Get(snapshot.Catalog.FindFirst(gpu, SensorRole.GpuTemperature)!.Id).Raw, 9);
        Assert.Equal(12.0, snapshot.Get(snapshot.Catalog.FindFirst(gpu, SensorRole.GpuUtilization)!.Id).Raw, 9);
        Assert.Equal(45.0, snapshot.Get(SensorRole.GpuPower).Raw, 9);
    }

    [Fact]
    public void A_runtime_suspended_gpu_is_not_read()
    {
        using var tree = new TempTree("desktop");
        tree.Write("sys/class/drm/card1/device/power/runtime_status", "suspended\n");
        using var run = new ProviderRun(Desktop(tree.Options));
        run.Sample();

        // Declared from the attributes that exist, but not read while asleep.
        Assert.True(double.IsNaN(run.Value($"{Gpu}/utilization")));
        tree.Write("sys/class/drm/card1/device/power/runtime_status", "active\n");
        run.Sample();
        Assert.Equal(12.0, run.Value($"{Gpu}/utilization"), 9);
    }

    [Fact]
    public void Cards_without_a_pci_device_are_skipped()
    {
        var links = new Dictionary<string, string>
        {
            ["drm/card1/device"] = "/sys/devices/platform/simple-framebuffer.0",
        };
        using var run = new ProviderRun(new DrmGpuProvider(Fixtures.Options("desktop"), Fixtures.Resolver(links)));
        run.Sample();
        Assert.Empty(run.Catalog.Sensors);
    }

    [Theory]
    [InlineData("0: 500Mhz \n1: 1900Mhz *\n2: 2482Mhz \n", 1.9e9)]
    [InlineData("S: 19Mhz *\n0: 500Mhz \n1: 2200Mhz \n", 19e6)]
    [InlineData("0: 96MHz \n1: 1249MHz *\n", 1.249e9)]
    public void Current_dpm_level_is_parsed(string content, double hertz)
    {
        Assert.True(DrmGpuProvider.TryParseDpmClock(Encoding.ASCII.GetBytes(content), out var actual));
        Assert.Equal(hertz, actual, 3);
    }

    [Theory]
    [InlineData("0: 500Mhz \n1: 1900Mhz \n")]
    [InlineData("1: fast *\n")]
    [InlineData("")]
    public void Dpm_tables_without_a_current_level_are_rejected(string content) =>
        Assert.False(DrmGpuProvider.TryParseDpmClock(Encoding.ASCII.GetBytes(content), out _));

    [Fact]
    public void A_gpu_that_appears_later_is_found_and_a_removed_one_dropped()
    {
        using var tree = new TempTree();
        tree.Directory("sys/class/drm");
        var links = new Dictionary<string, string>
        {
            ["drm/card1/device"] = "/sys/devices/pci0000:00/0000:00:01.1/0000:01:00.0/0000:02:00.0/0000:03:00.0",
        };
        using var run = new ProviderRun(new DrmGpuProvider(tree.Options, Fixtures.Resolver(links)));
        run.Sample();
        Assert.Empty(run.Catalog.Sensors);

        // An eGPU is connected; its connector entries alone are not GPUs.
        tree.Write("sys/class/drm/card1/device/gpu_busy_percent", "7\n");
        tree.Write("sys/class/drm/card1/device/vendor", "0x1002\n");
        run.Sample(TimeSpan.FromSeconds(4));
        Assert.Empty(run.Catalog.Sensors);
        run.Sample(TimeSpan.FromSeconds(1));
        Assert.Equal(7.0, run.Value($"{Gpu}/utilization"), 9);

        // A new connector of the same card is not a new GPU: no rediscovery.
        var version = run.Catalog.Version;
        tree.Directory("sys/class/drm/card1-DP-3");
        run.Sample(TimeSpan.FromSeconds(5));
        Assert.Equal(version, run.Catalog.Version);

        Directory.Delete(Path.Combine(tree.Root, "sys", "class", "drm", "card1"), recursive: true);
        run.Sample(TimeSpan.FromSeconds(5));
        Assert.Empty(run.Catalog.Sensors);
    }
}
