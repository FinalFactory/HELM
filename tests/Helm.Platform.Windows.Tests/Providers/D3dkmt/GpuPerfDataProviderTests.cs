using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Providers;
using Helm.Platform.Windows.Providers.D3dkmt;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Providers.D3dkmt;

/// <summary>Live checks against the machine's GPUs (non-elevated).</summary>
[SupportedOSPlatform("windows")]
public class GpuPerfDataProviderTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void At_least_one_gpu_reports_a_plausible_temperature_on_the_engine_component()
    {
        using var harness = new ProviderHarness(new GpuPerfDataProvider());
        harness.Sampler.Initialize();
        var requests = harness.Sampler.Catalog.Sensors.Where(static s => s.Cost == SensorCost.High)
            .Select(s => harness.Sampler.Request(s.Id)).ToList();
        var snapshot = harness.Run(1, TimeSpan.Zero);
        var catalog = snapshot.Catalog;
        requests.ForEach(static r => r.Dispose());
        Assert.Null(harness.Status.LastError);
        foreach (var diagnostic in harness.Status.Diagnostics)
        {
            output.WriteLine($"diagnostic: {diagnostic}");
        }

        // The same ids as the engine counters (GpuAdapters.ComponentId), so both providers merge on one component.
        var hardwareIds = GpuAdapters.Enumerate().Where(static a => a.IsHardware).Select(static a => a.ComponentId)
            .ToHashSet();
        var temperatures = 0;
        foreach (var gpu in catalog.Components.Where(static c => c.Kind == ComponentKind.Gpu))
        {
            output.WriteLine($"{gpu}");
            Assert.Contains(gpu.Id, hardwareIds);
            foreach (var sensor in catalog.GetSensors(gpu.Id))
            {
                output.WriteLine($"  {sensor.Id} ({sensor.Role}) = {snapshot[sensor]}");
                Assert.StartsWith(gpu.Id.Value + "/d3d/", sensor.Id.Value, StringComparison.Ordinal);
            }

            if (catalog.FindFirst(gpu.Id, SensorRole.GpuTemperature) is { } temperature)
            {
                Assert.True(snapshot[temperature].TryGet(out var celsius), $"{temperature.Id} has no value");
                Assert.InRange(celsius, 10, 110);
                temperatures++;
            }

            if (catalog.FindFirst(gpu.Id, SensorRole.GpuCoreClock) is { } clock)
            {
                Assert.Equal(SensorCost.High, clock.Cost);
                Assert.True(snapshot[clock].TryGet(out var hertz), $"{clock.Id} requested but has no value");
                Assert.InRange(hertz, 0, 5e9);
            }
        }

        if (GpuPerfDataProvider.Probe() is not null ||
            !GpuAdapters.Enumerate().Any(static a => a.IsHardware && a.IdKind == GpuIdKind.Pci))
        {
            output.WriteLine("No PCI WDDM 2.4+ adapter perf data on this machine (e.g. Hyper-V VM); skipping temperature assertion.");
            Assert.NotEmpty(harness.Status.Diagnostics);
            return;
        }

        Assert.True(temperatures > 0, "no GPU reports a temperature: " + string.Join("; ", harness.Status.Diagnostics));
    }

    [WindowsFact]
    public void This_machine_reports_both_gpus()
    {
        // Development machine: RTX 4090 (fan with a maximum, stopped at idle) and the Radeon iGPU (no fan).
        using var harness = new ProviderHarness(new GpuPerfDataProvider());
        var snapshot = harness.Run(1, TimeSpan.Zero);
        var catalog = snapshot.Catalog;
        var amd = GpuAdapters.Enumerate().FirstOrDefault(static a => a.IsHardware && a.VendorId == 0x1002);
        var nvidia = GpuAdapters.Enumerate().FirstOrDefault(static a => a.IsHardware && a.VendorId == 0x10DE);
        if (amd is null || nvidia is null)
        {
            output.WriteLine("Not the development machine; skipped.");
            return;
        }

        Assert.NotNull(catalog.FindFirst(amd.ComponentId, SensorRole.GpuTemperature));
        Assert.Null(catalog.FindFirst(amd.ComponentId, SensorRole.GpuFanSpeed));
        Assert.NotNull(catalog.FindFirst(nvidia.ComponentId, SensorRole.GpuTemperature));
        var fan = catalog.FindFirst(nvidia.ComponentId, SensorRole.GpuFanSpeed);
        Assert.NotNull(fan);
        Assert.True(snapshot[fan].TryGet(out var rpm));
        Assert.InRange(rpm, 0, 5000);
    }

    [WindowsFact]
    public void Warm_samples_do_not_allocate_including_the_presence_check()
    {
        // Manual time: the provider's 2 s interval and 10 s presence check pass without waiting.
        var time = new ManualTimeProvider();
        var provider = new GpuPerfDataProvider();
        using var sampler = new SensorSampler([provider], timeProvider: time);
        var defaults = MeasureWarm(sampler, time);
        var status = sampler.GetProviderStatuses()[0];
        output.WriteLine($"defaults: last {status.LastSampleDuration.TotalMilliseconds:F4} ms, sensors {status.SensorCount}");

        // Requested engine clocks and voltages take the node query path.
        var requests = sampler.Catalog.Sensors.Where(static s => s.Cost == SensorCost.High)
            .Select(s => sampler.Request(s.Id)).ToList();
        var requested = MeasureWarm(sampler, time);
        status = sampler.GetProviderStatuses()[0];
        output.WriteLine($"{requests.Count} on-demand sensors requested: last " +
            $"{status.LastSampleDuration.TotalMilliseconds:F4} ms, catalog v{sampler.Catalog.Version}");
        requests.ForEach(static r => r.Dispose());

        Assert.Equal(1, sampler.Catalog.Version);
        Assert.Equal(0, defaults);
        Assert.Equal(0, requested);
    }

    private static long MeasureWarm(SensorSampler sampler, ManualTimeProvider time)
    {
        // 12.5 s of warm-up: the 10 s presence check runs once before measuring, so its first call is not measured.
        for (var i = 0; i < 5; i++)
        {
            time.Advance(TimeSpan.FromSeconds(2.5));
            sampler.SampleOnce();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromSeconds(2.5));
            sampler.SampleOnce();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}

/// <summary>A clock that only moves when told to.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks = TimeSpan.TicksPerHour;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public void Advance(TimeSpan by) => _ticks += by.Ticks;
}
