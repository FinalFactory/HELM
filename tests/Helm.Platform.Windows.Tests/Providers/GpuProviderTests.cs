using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Providers;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Providers;

[SupportedOSPlatform("windows")]
public class GpuProviderTests(ITestOutputHelper output)
{
    private const double GiB = 1024.0 * 1024 * 1024;

    [WindowsFact]
    public void Enumerate_returns_adapters_with_names_and_luids()
    {
        var adapters = GpuAdapters.Enumerate();
        foreach (var adapter in adapters)
        {
            output.WriteLine($"{adapter.LuidText} {adapter.Name} pci={adapter.Address} software={adapter.IsSoftware} " +
                $"indirect={adapter.IsIndirectDisplay} id={adapter.ComponentId} ({adapter.IdKind}) " +
                $"path={adapter.DeviceInstancePath} driver={adapter.DriverVersion} " +
                $"ids={adapter.VendorId:x4}:{adapter.DeviceId:x4} " +
                $"dedicated={adapter.DedicatedVideoMemory / GiB:F2} GiB " +
                $"shared={adapter.SharedSystemMemory / GiB:F2} GiB");
            Assert.False(string.IsNullOrWhiteSpace(adapter.Name));
            Assert.NotEqual(0UL, adapter.Luid);
        }

        Assert.Contains(adapters, static a => a.IsHardware);

        // On machines with a PCI GPU, verify its PCI device instance path and driver version.
        // Virtual display adapters (such as Microsoft Hyper-V Video on VMBus) are not PCI devices.
        foreach (var adapter in adapters.Where(static a => a.IsHardware && a.IdKind == GpuIdKind.Pci))
        {
            Assert.StartsWith(@"PCI\", adapter.DeviceInstancePath, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(adapter.DriverVersion);
        }
    }

    [WindowsFact]
    public void Gpus_have_pci_ids_and_plausible_values()
    {
        using var harness = new ProviderHarness(new GpuProvider());
        var snapshot = harness.Run(3, TimeSpan.FromMilliseconds(700));
        var catalog = snapshot.Catalog;
        output.WriteLine($"status: {harness.Status}, catalog v{catalog.Version}");
        Assert.Null(harness.Status.LastError);

        var gpus = catalog.Components.Where(static c => c.Kind == ComponentKind.Gpu).ToArray();
        if (!GpuAdapters.Enumerate().Any(static a => a.IsHardware && a.IdKind == GpuIdKind.Pci))
        {
            output.WriteLine("No PCI hardware GPU on this machine (e.g. headless/VM); skipping hardware assertions.");
            return;
        }

        Assert.NotEmpty(gpus);
        foreach (var gpu in gpus)
        {
            output.WriteLine($"{gpu}: {string.Join(", ", gpu.Properties.Select(static p => $"{p.Key}={p.Value}"))}");
            foreach (var sensor in catalog.GetSensors(gpu.Id))
            {
                output.WriteLine($"  {sensor.Id} = {snapshot[sensor]}");
                Assert.StartsWith(gpu.Id.Value + "/d3d/", sensor.Id.Value, StringComparison.Ordinal);
            }

            Assert.StartsWith("gpu/pci-0000:", gpu.Id.Value, StringComparison.Ordinal);
            Assert.Equal(ComponentIds.System, gpu.Parent);
            Assert.True(gpu.TryGetPciAddress(out var address));
            Assert.Equal(gpu.Id, ComponentIds.GpuByPci(address));
            Assert.Matches("^[0-9a-f]{4}$", gpu.GetProperty(ComponentProperties.PciVendorId));
            Assert.Matches("^[0-9a-f]{4}$", gpu.GetProperty(ComponentProperties.PciDeviceId));
            Assert.True(gpu.TryGetUInt64(ComponentProperties.DedicatedMemoryBytes, out _));
            Assert.True(gpu.TryGetUInt64(ComponentProperties.SharedMemoryBytes, out var shared) && shared > 0);
            Assert.False(string.IsNullOrEmpty(gpu.GetProperty(ComponentProperties.Model)));
            Assert.False(string.IsNullOrEmpty(gpu.GetProperty(ComponentProperties.Vendor)));
            Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", gpu.GetProperty(ComponentProperties.Driver));

            var utilization = catalog.FindFirst(gpu.Id, SensorRole.GpuUtilization);
            Assert.NotNull(utilization);
            Assert.True(snapshot[utilization].TryGet(out var load), $"{gpu.Id} has no utilization value");
            Assert.InRange(load, 0, 100);

            foreach (var sensor in catalog.GetSensors(gpu.Id).Where(static s => s.Kind == SensorKind.Utilization))
            {
                Assert.True(snapshot[sensor].TryGet(out var value), $"{sensor.Id} has no value");
                Assert.InRange(value, 0, 100);
            }

            var used = catalog.FindFirst(gpu.Id, SensorRole.GpuMemoryUsed);
            if (used is not null)
            {
                Assert.True(snapshot[used].TryGet(out var bytes));
                Assert.True(bytes >= 0);
            }
        }
    }

    [WindowsFact]
    public void Nvidia_and_amd_adapters_are_found_on_this_machine()
    {
        var hardware = GpuAdapters.Enumerate().Where(static a => a.IsHardware).ToArray();
        var nvidia = hardware.FirstOrDefault(static a => a.VendorName == "NVIDIA");
        var amd = hardware.FirstOrDefault(static a => a.VendorName == "AMD");
        if (nvidia is null && amd is null)
        {
            output.WriteLine("Neither an NVIDIA nor an AMD adapter here; nothing machine-specific to check.");
            return;
        }

        using var harness = new ProviderHarness(new GpuProvider());
        var snapshot = harness.Run(3, TimeSpan.FromMilliseconds(500));
        foreach (var adapter in new[] { nvidia, amd }.OfType<GpuAdapterInfo>())
        {
            Assert.NotNull(adapter.Address);
            var id = adapter.ComponentId;
            Assert.True(snapshot.Catalog.TryGetComponent(id, out var component), $"{id} was not declared");
            Assert.Equal(adapter.Name, component.Name);
            var total = snapshot.Catalog.FindFirst(id, SensorRole.GpuMemoryTotal);
            var totalText = total is null
                ? "none"
                : (snapshot[total].Raw / GiB).ToString("F2", CultureInfo.InvariantCulture);
            output.WriteLine($"{id} {adapter.Name}: dedicated total {totalText} GiB");
            if (adapter.Name.Contains("RTX 4090", StringComparison.OrdinalIgnoreCase))
            {
                Assert.NotNull(total);
                Assert.InRange(snapshot[total].Raw / GiB, 22, 24.5);
            }
        }
    }

    [WindowsFact]
    public void Discovery_learns_engines_without_a_sample()
    {
        // Regression: a single PDH collection cannot format the rate counter, so discovery saw no instance names,
        // declared nothing and needed a topology change on the first sample.
        using var harness = new ProviderHarness(new GpuProvider());
        harness.Sampler.Initialize();

        if (!GpuAdapters.Enumerate().Any(static a => a.IsHardware && a.IdKind == GpuIdKind.Pci))
        {
            output.WriteLine("No PCI hardware GPU on this machine; skipping engine assertion.");
            return;
        }

        Assert.NotEmpty(harness.Sampler.Catalog.FindAll(SensorRole.GpuUtilization));
        Assert.Equal(1, harness.Sampler.Catalog.Version);
    }

    [WindowsFact]
    public void Warm_samples_do_not_allocate()
    {
        var provider = new GpuProvider();
        using var harness = new ProviderHarness(provider);
        _ = harness.Run(6, TimeSpan.FromMilliseconds(100));

        // A process that starts using a new engine class mid-run triggers one rediscovery, which allocates; retry once.
        var allocated = harness.MeasureAllocations(20, TimeSpan.FromMilliseconds(50));
        if (allocated != 0)
        {
            output.WriteLine($"first run allocated {allocated} bytes; catalog v{harness.Sampler.Catalog.Version}");
            allocated = harness.MeasureAllocations(20, TimeSpan.FromMilliseconds(50));
        }

        var status = harness.Status;
        output.WriteLine($"samples {status.SampleCount}, " +
            $"average {status.AverageSampleDuration.TotalMilliseconds:F3} ms, " +
            $"last {status.LastSampleDuration.TotalMilliseconds:F3} ms, sensors {status.SensorCount}, " +
            $"names parsed in the last sample {provider.EngineNamesParsed} of {provider.EngineInstances}");
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Steady_state_reports_no_topology_change()
    {
        // Every declared adapter must be found present in the memory counters on every tick; a false "removed" would
        // rebuild the catalog and blank the GPU.
        var provider = new GpuProvider();
        using var harness = new ProviderHarness(provider);
        var snapshot = harness.Run(15, TimeSpan.FromMilliseconds(100));
        output.WriteLine($"catalog v{snapshot.Catalog.Version}, status {harness.Status}");
        foreach (var diagnostic in harness.Status.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        // A process that starts using a new engine class may add one rediscovery; a flapping presence check adds many.
        Assert.InRange(snapshot.Catalog.Version, 1, 2);
        foreach (var gpu in snapshot.Catalog.Components.Where(static c => c.Kind == ComponentKind.Gpu))
        {
            var utilization = snapshot.Catalog.FindFirst(gpu.Id, SensorRole.GpuUtilization)!;
            Assert.True(snapshot[utilization].IsAvailable, $"{gpu.Id} utilization");
        }
    }
}
