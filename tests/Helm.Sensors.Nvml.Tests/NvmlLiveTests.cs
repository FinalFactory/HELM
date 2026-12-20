using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Helm.Core.Sensors;
using Xunit.Abstractions;

namespace Helm.Sensors.Nvml.Tests;

/// <summary>
/// Runs against the real driver. Passes without an NVIDIA GPU (nothing to check); with one, the values must be
/// plausible.
/// </summary>
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
public sealed partial class NvmlLiveTests(ITestOutputHelper output)
{
    [NvidiaFact]
    public void Live_gpu_reports_plausible_values_without_allocating()
    {
        var api = NvmlApi.TryLoad(NvmlApi.DefaultCandidates(), out var loadError);
        if (api is null)
        {
            output.WriteLine("NVML not loaded: " + (loadError ?? "no library"));
            return;
        }

        var fast = NvmlSensorProvider.TryCreate(api, NvmlSensorSet.Fast, out var initError);
        if (fast is null)
        {
            output.WriteLine("NVML did not initialize: " + initError);
            return;
        }

        var slow = NvmlSensorProvider.TryCreate(api, NvmlSensorSet.Slow, out initError);
        Assert.True(slow is not null, initError);
        using var sampler = new SensorSampler([fast, slow]);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);
        sampler.Initialize();
        var requests = sampler.Catalog.Sensors.Where(s => s.Cost == SensorCost.High)
            .Select(s => sampler.Request(s.Id)).ToArray();
        sampler.SampleOnce();

        var catalog = sampler.Catalog;
        var gpus = catalog.Components.Where(c => c.Kind == ComponentKind.Gpu).ToArray();
        Assert.NotEmpty(gpus);

        var snapshot = store.Capture();
        foreach (var gpu in gpus)
        {
            output.WriteLine($"{gpu}  {string.Join(", ", gpu.Properties.Select(p => $"{p.Key}={p.Value}"))}");
            foreach (var sensor in catalog.GetSensors(gpu.Id))
            {
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {sensor.Id,-45} {SensorFormatter.Format(snapshot[sensor], sensor),14}  " +
                    $"raw={snapshot[sensor]}"));
            }

            Assert.Matches(PciComponentId(), gpu.Id.Value);
            AssertRange(snapshot, catalog, gpu.Id, SensorRole.GpuUtilization, 0, 100);
            AssertRange(snapshot, catalog, gpu.Id, SensorRole.GpuTemperature, 10, 110);
            var total = AssertRange(snapshot, catalog, gpu.Id, SensorRole.GpuMemoryTotal, 1, double.MaxValue);
            AssertRange(snapshot, catalog, gpu.Id, SensorRole.GpuMemoryUsed, 0, total);
            AssertRange(snapshot, catalog, gpu.Id, SensorRole.GpuPower, double.Epsilon, 2000);
            AssertRange(snapshot, catalog, gpu.Id, SensorRole.GpuCoreClock, 1e6, 5e9);
            if (gpu.Name.Contains("RTX 4090", StringComparison.Ordinal))
            {
                // 24 GiB board; NVML reports a little less than the nominal size (24564 MiB on driver 591.86).
                Assert.InRange(total / (1L << 30), 23.5, 24.0);
            }
        }

        for (var i = 0; i < 20; i++)
        {
            sampler.SampleOnce();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            sampler.SampleOnce();
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"allocated {allocated} B over 200 warm ticks");
        foreach (var status in sampler.GetProviderStatuses())
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{status.Name}: {status.State}, {status.SensorCount} sensors, {status.SampleCount} samples, " +
                $"avg {status.AverageSampleDuration.TotalMilliseconds:F3} ms, " +
                $"last {status.LastSampleDuration.TotalMilliseconds:F3} ms"));
            Assert.Equal(ProviderState.Active, status.State);
        }

        foreach (var request in requests)
        {
            request.Dispose();
        }

        Assert.Equal(0, allocated);
    }

    [NvidiaFact]
    public void Dispose_is_idempotent_on_the_real_library()
    {
        var api = NvmlApi.TryLoad(NvmlApi.DefaultCandidates(), out _);
        if (api is null || NvmlSensorProvider.TryCreate(api, NvmlSensorSet.Fast, out _) is not { } provider)
        {
            return;
        }

        provider.Dispose();
        provider.Dispose();
        Assert.Throws<ObjectDisposedException>(() => provider.Discover(null!));
    }

    private static double AssertRange(SensorSnapshot snapshot, SensorCatalog catalog, ComponentId gpu, SensorRole role,
        double low, double high)
    {
        var sensor = catalog.FindFirst(gpu, role);
        Assert.True(sensor is not null, $"{gpu} has no {role} sensor");
        Assert.True(snapshot[sensor].TryGet(out var value), $"{sensor.Id} has no value");
        Assert.InRange(value, low, high);
        return value;
    }

    [GeneratedRegex(@"^gpu/pci-[0-9a-f]{4}:[0-9a-f]{2}:[0-9a-f]{2}\.[0-7]$")]
    private static partial Regex PciComponentId();
}
