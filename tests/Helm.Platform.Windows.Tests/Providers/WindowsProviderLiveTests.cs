using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Pdh;
using Helm.Platform.Windows.Providers;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Providers;

[SupportedOSPlatform("windows")]
public class WindowsProviderLiveTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Thermal_zones_report_plausible_temperatures_or_are_absent()
    {
        var reason = ThermalZoneProvider.Probe();
        output.WriteLine($"probe: {reason ?? "available"}");

        using var harness = new ProviderHarness(new ThermalZoneProvider());
        var snapshot = harness.Run(2, TimeSpan.FromMilliseconds(200));
        output.WriteLine($"status: {harness.Status}");
        Assert.Null(harness.Status.LastError);

        var zones = snapshot.Catalog.Components.Where(static c => c.Kind == ComponentKind.ThermalZone).ToArray();
        Assert.Equal(reason is null, zones.Length > 0);
        foreach (var zone in zones)
        {
            var sensor = Assert.Single(snapshot.Catalog.GetSensors(zone.Id));
            output.WriteLine($"{zone}: {snapshot[sensor]} °C");
            Assert.StartsWith("thermal/", zone.Id.Value, StringComparison.Ordinal);
            if (snapshot[sensor].TryGet(out var celsius))
            {
                Assert.InRange(celsius, -40, 150);
            }
        }
    }

    [WindowsFact]
    public void System_activity_counters_have_values()
    {
        using var harness = new ProviderHarness(new SystemActivityProvider());
        using var queueRequest =
            harness.Sampler.Request(SensorId.Create(ComponentIds.System, "windows/processor-queue-length"));
        var snapshot = harness.Run(2, TimeSpan.FromMilliseconds(500));
        output.WriteLine($"status: {harness.Status}");
        Assert.Null(harness.Status.LastError);

        Assert.True(snapshot.Catalog.TryGetComponent(ComponentIds.System, out var system));
        Assert.Equal(ComponentKind.System, system.Kind);
        Assert.Null(system.Parent);
        foreach (var sensor in snapshot.Catalog.GetSensors(ComponentIds.System))
        {
            output.WriteLine($"{sensor.Id} = {SensorFormatter.Format(snapshot[sensor], sensor)} ({sensor.Cost})");
        }

        double Get(string key) => snapshot.Get(SensorId.Create(ComponentIds.System, key)).Raw;
        Assert.InRange(Get("windows/processes"), 10, 100_000);
        Assert.True(Get("windows/threads") > Get("windows/processes"));
        Assert.True(Get("windows/handles") > Get("windows/threads"));
        Assert.True(Get("windows/context-switches") > 0);
        Assert.True(Get("windows/system-calls") > 0);
        Assert.True(Get("windows/page-faults") >= 0);
        Assert.True(Get("windows/hard-faults") >= 0);
        Assert.InRange(Get("windows/processor-queue-length"), 0, 100_000);
    }

    [WindowsFact]
    public void System_activity_rates_agree_with_pdh()
    {
        // The SYSTEM_PERFORMANCE_INFORMATION offsets are not in the SDK; PDH reads the same kernel counters, so over
        // the same second both must agree roughly. A wrong offset reads another counter, off by orders of magnitude.
        using var pdh = PdhQuery.TryOpen()!;
        var contextSwitches = pdh.TryAddCounter(@"\System\Context Switches/sec")!;
        var systemCalls = pdh.TryAddCounter(@"\System\System Calls/sec")!;
        var pageFaults = pdh.TryAddCounter(@"\Memory\Page Faults/sec")!;
        var pagesInput = pdh.TryAddCounter(@"\Memory\Pages Input/sec")!;

        using var harness = new ProviderHarness(new SystemActivityProvider());
        harness.Sampler.SampleOnce();
        Assert.True(pdh.Collect());
        Thread.Sleep(1000);
        harness.Sampler.SampleOnce();
        Assert.True(pdh.Collect());
        var snapshot = harness.Store.Capture();

        Compare(contextSwitches, "windows/context-switches", 1000);
        Compare(systemCalls, "windows/system-calls", 1000);
        Compare(pageFaults, "windows/page-faults", 1000);
        Compare(pagesInput, "windows/hard-faults", 1000);

        void Compare(PdhCounter counter, string key, double minimumForRatio)
        {
            Assert.True(counter.TryGetValue(out var expected), counter.Path);
            var actual = snapshot.Get(SensorId.Create(ComponentIds.System, key)).Raw;
            output.WriteLine($"{key}: provider {actual:F0}/s, PDH {expected:F0}/s");
            Assert.True(actual >= 0, key);
            if (expected >= minimumForRatio)
            {
                Assert.InRange(actual / expected, 0.5, 2);
            }
        }
    }

    [WindowsFact]
    public void Queue_length_pdh_query_is_opened_only_when_requested()
    {
        var provider = new SystemActivityProvider();
        using var harness = new ProviderHarness(provider);
        var queue = SensorId.Create(ComponentIds.System, "windows/processor-queue-length");
        var snapshot = harness.Run(2, TimeSpan.FromMilliseconds(50));
        Assert.False(provider.HasQueueQuery);
        Assert.False(snapshot.Get(queue).IsAvailable);

        using (harness.Sampler.Request(queue))
        {
            snapshot = harness.Run(1, TimeSpan.Zero);
        }

        Assert.True(provider.HasQueueQuery);
        Assert.True(snapshot.Get(queue).IsAvailable);
        Assert.Equal(1, snapshot.Catalog.Version);
    }

    [WindowsFact]
    public void System_activity_rates_wait_for_a_full_interval()
    {
        using var harness = new ProviderHarness(new SystemActivityProvider());
        var snapshot = harness.Run(1, TimeSpan.Zero);

        Assert.False(snapshot.Get(SensorId.Create(ComponentIds.System, "windows/context-switches")).IsAvailable);
        Assert.True(snapshot.Get(SensorId.Create(ComponentIds.System, "windows/processes")).IsAvailable);
    }

    [WindowsFact]
    public void System_activity_warm_samples_do_not_allocate()
    {
        using var harness = new ProviderHarness(new SystemActivityProvider());
        _ = harness.Run(3, TimeSpan.FromMilliseconds(50));

        var allocated = harness.MeasureAllocations(20, TimeSpan.FromMilliseconds(20));
        var status = harness.Status;
        output.WriteLine(
            $"samples {status.SampleCount}, average {status.AverageSampleDuration.TotalMilliseconds:F3} ms");
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Thermal_warm_samples_do_not_allocate()
    {
        if (ThermalZoneProvider.Probe() is { } reason)
        {
            output.WriteLine(reason);
            return;
        }

        // MinimumInterval is 2 s; a provider that is not due is not called, so wait it out between samples.
        using var harness = new ProviderHarness(new ThermalZoneProvider());
        _ = harness.Run(2, TimeSpan.FromSeconds(2));
        var allocated = harness.MeasureAllocations(2, TimeSpan.FromSeconds(2));
        output.WriteLine($"samples {harness.Status.SampleCount}, average " +
            $"{harness.Status.AverageSampleDuration.TotalMilliseconds:F3} ms");
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Battery_is_declared_only_when_present()
    {
        var present = BatteryProvider.IsPresent();
        output.WriteLine($"battery present: {present}; battery devices: "
            + string.Join(", ", BatteryDevices.ListInterfaces()) + $"; units {BatteryDevices.QueryUnits()}");
        Assert.NotNull(present);

        using var harness = new ProviderHarness(new BatteryProvider());
        var snapshot = harness.Run(1, TimeSpan.Zero);
        Assert.Null(harness.Status.LastError);

        var battery = ComponentIds.Battery("0");
        if (present.Value)
        {
            Assert.True(snapshot.Catalog.TryGetComponent(battery, out _));
            Assert.True(snapshot.Get(SensorId.Create(battery, "level")).TryGet(out var level));
            Assert.InRange(level, 0, 100);
        }
        else
        {
            Assert.Empty(snapshot.Catalog.Sensors);
            Assert.False(snapshot.Catalog.TryGetComponent(battery, out _));
            Assert.Contains(harness.Status.Diagnostics, static d => d.Contains("No battery", StringComparison.Ordinal));
        }
    }

    [WindowsFact]
    public void Battery_provider_is_registered_even_without_a_battery()
    {
        // Regression: a UPS plugged in after start never appeared, because the provider was only registered when a
        // battery was present at configure time.
        using var services = PlatformBuilder.Build(new RecordingBackend());
        var providers = services.CreateSensorProviders();
        try
        {
            Assert.Contains(providers, static p => p.Name == "windows.battery");
        }
        finally
        {
            foreach (var provider in providers)
            {
                provider.Dispose();
            }
        }
    }

    [WindowsFact]
    public void Register_adds_available_providers_and_explains_the_rest()
    {
        var builder = new RecordingBackend();
        using var services = PlatformBuilder.Build(builder);
        var providers = services.CreateSensorProviders();
        try
        {
            var names = providers.Select(static p => p.Name).ToArray();
            output.WriteLine("providers: " + string.Join(", ", names));
            foreach (var diagnostic in services.Diagnostics)
            {
                output.WriteLine("diagnostic: " + diagnostic);
            }

            Assert.Contains("windows.system", names);
            Assert.Equal(GpuProvider.Probe() is null, names.Contains("windows.gpu"));
            Assert.Equal(ThermalZoneProvider.Probe() is null, names.Contains("windows.thermal"));
            Assert.Equal(BatteryProvider.Probe() is null, names.Contains("windows.battery"));

            Assert.Equal(Helm.Platform.Windows.Providers.Emi.EnergyMeterProvider.Probe() is null,
                names.Contains("windows.emi"));
            Assert.Equal(Helm.Platform.Windows.Providers.D3dkmt.GpuPerfDataProvider.Probe() is null,
                names.Contains("windows.gpu.sensors"));

            // Every one of the six providers is either registered or explained.
            Assert.Equal(6 - names.Length,
                services.Diagnostics.Count(static d => d.StartsWith("windows.", StringComparison.Ordinal)));
        }
        finally
        {
            foreach (var provider in providers)
            {
                provider.Dispose();
            }
        }
    }

    /// <summary>Runs only the provider registrations, not the domain sources of the full Windows backend.</summary>
    private sealed class RecordingBackend : IPlatformBackend
    {
        public string Name => "windows-providers";

        public void Configure(PlatformBuilder builder) => WindowsProviders.Register(builder);
    }
}
