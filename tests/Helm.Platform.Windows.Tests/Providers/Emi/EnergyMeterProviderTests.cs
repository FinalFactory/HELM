using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Providers.Emi;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Providers.Emi;

/// <summary>Live checks against the machine's energy meters (non-elevated).</summary>
[SupportedOSPlatform("windows")]
public partial class EnergyMeterProviderTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Measurement_struct_matches_emi_h() => Assert.Equal(16, Unsafe.SizeOf<EmiChannelMeasurementData>());

    [WindowsFact]
    public void Present_meters_open_without_elevation_and_have_channels()
    {
        var paths = EnergyMeterDevice.ListPresent();
        output.WriteLine($"{paths.Count} present energy meter interfaces");
        if (paths.Count == 0)
        {
            Assert.NotNull(EnergyMeterProvider.Probe());
            return;
        }

        var channels = 0;
        foreach (var path in paths)
        {
            using var device = EnergyMeterDevice.TryOpen(path, out var error);
            Assert.True(device is not null, $"{path}: {error}");
            Assert.True(device.TryMeasure(), $"{path}: IOCTL_EMI_GET_MEASUREMENT failed");
            var names = device.Metadata.Channels;
            for (var i = 0; i < names.Count; i++)
            {
                var m = device.Measurements[i];
                output.WriteLine($"v{device.Version} {device.Metadata.Oem}/{device.Metadata.Model} {names[i].Name}: " +
                    $"{m.AbsoluteEnergy} pWh at {m.AbsoluteTime} x 100 ns");
                Assert.True(m.AbsoluteTime > 0);
                channels++;
            }
        }

        Assert.True(channels >= 1);
    }

    /// <summary>
    /// Live: package and core power are plausible at rest and under full load, cores never exceed the package, and
    /// the package draws more under load. The rise is only required when the machine was quiet during the rest
    /// window: other tests running in parallel can already load every core, and then package power cannot rise
    /// reliably (it may even fall when they stop). Plausibility and cores &lt;= package are always checked.
    /// </summary>
    [WindowsFact]
    public void Package_power_is_plausible_idle_and_under_load()
    {
        if (EnergyMeterDevice.ListPresent().Count == 0)
        {
            output.WriteLine("No ACPI EMI energy meters on this machine; skipping live power test.");
            Assert.NotNull(EnergyMeterProvider.Probe());
            return;
        }

        using var harness = new ProviderHarness(new EnergyMeterProvider());
        harness.Sampler.Initialize();
        var requests = RequestCores(harness);
        var before = SystemBusy.Now();
        var idle = harness.Run(2, TimeSpan.FromMilliseconds(1000));
        var restBusy = SystemBusy.Now().FractionSince(before);
        var catalog = idle.Catalog;
        Assert.NotEmpty(requests);
        Assert.Null(harness.Status.LastError);
        foreach (var diagnostic in harness.Status.Diagnostics)
        {
            output.WriteLine($"diagnostic: {diagnostic}");
        }

        var package = catalog.FindFirst(SensorRole.CpuPackagePower);
        Assert.NotNull(package);
        Assert.Equal(ComponentIds.CpuPackage(0).Value + "/power", package.Id.Value);
        Assert.True(idle[package].TryGet(out var idleWatts), "no package power after two samples");
        output.WriteLine($"rest: package {idleWatts:F1} W, machine {restBusy:P0} busy");
        Assert.InRange(idleWatts, 5, 400);

        var energy = catalog.Sensors.Single(static s => s.Id.Value == "cpu/0/energy");
        Assert.True(idle[energy].TryGet(out var joules) && joules > 0);

        var cores = catalog.Sensors.Where(static s => s.Id.Value.Contains("/physical-core/", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(requests.Count, cores.Length);
        AssertCoresWithinPackage(idle, cores, idleWatts, "rest");

        // Load every logical processor and sample again.
        using var stop = new CancellationTokenSource();
        var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
        {
            var x = 1.0;
            while (!stop.IsCancellationRequested)
            {
                x = Math.Sqrt(x + 1.0);
            }

            GC.KeepAlive(x);
        }) { IsBackground = true }).ToList();
        threads.ForEach(static t => t.Start());
        try
        {
            Thread.Sleep(500);
            harness.Sampler.SampleOnce();
            Thread.Sleep(1000);
            harness.Sampler.SampleOnce();
        }
        finally
        {
            stop.Cancel();
            threads.ForEach(static t => t.Join());
        }

        var loaded = harness.Store.Capture();
        Assert.True(loaded[package].TryGet(out var loadWatts));
        output.WriteLine($"load ({Environment.ProcessorCount} threads): package {loadWatts:F1} W");
        Assert.InRange(loadWatts, 5, 400);
        AssertCoresWithinPackage(loaded, cores, loadWatts, "load");

        if (restBusy < QuietMachine)
        {
            Assert.True(loadWatts > idleWatts,
                $"package power did not rise under load ({idleWatts:F1} -> {loadWatts:F1} W, rest {restBusy:P0} busy)");
        }
        else
        {
            output.WriteLine($"rise not checked: the machine was {restBusy:P0} busy during the rest window");
        }

        requests.ForEach(static r => r.Dispose());
    }

    /// <summary>Below this share of busy CPU time the rest window counts as quiet (the rise is then required).</summary>
    private const double QuietMachine = 0.3;

    private void AssertCoresWithinPackage(SensorSnapshot snapshot, SensorDescriptor[] cores, double packageWatts,
        string phase)
    {
        double coreSum = 0;
        foreach (var core in cores)
        {
            Assert.True(snapshot[core].TryGet(out var watts), $"{phase}: {core.Id} has no value");
            Assert.InRange(watts, 0, 100);
            coreSum += watts;
        }

        output.WriteLine($"{phase}: {cores.Length} cores, sum {coreSum:F1} W");
        // 5 % for the two meters being read a few microseconds apart.
        Assert.True(coreSum <= packageWatts * 1.05,
            $"{phase}: cores draw more than the package ({coreSum:F1} > {packageWatts:F1} W)");
    }

    /// <summary>System-wide CPU times from GetSystemTimes (all processors, 100 ns units; kernel includes idle).</summary>
    private readonly record struct SystemBusy(long Idle, long Total)
    {
        public static SystemBusy Now()
        {
            Assert.True(GetSystemTimes(out var idle, out var kernel, out var user));
            return new SystemBusy(idle, kernel + user);
        }

        /// <summary>Share of CPU time that was not idle since <paramref name="earlier"/>, 0 to 1.</summary>
        public double FractionSince(SystemBusy earlier)
        {
            var total = Total - earlier.Total;
            return total <= 0 ? 0 : 1 - ((double)(Idle - earlier.Idle) / total);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [WindowsFact]
    public void Core_power_is_on_demand_and_only_the_package_meter_is_read_by_default()
    {
        if (EnergyMeterDevice.ListPresent().Count == 0)
        {
            output.WriteLine("No ACPI EMI energy meters on this machine; skipping live core power test.");
            return;
        }

        using var harness = new ProviderHarness(new EnergyMeterProvider());
        var snapshot = harness.Run(3, TimeSpan.FromMilliseconds(200));
        var catalog = snapshot.Catalog;

        var cores = catalog.Sensors.Where(static s => s.Id.Value.Contains("/physical-core/", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(cores);
        Assert.All(cores, static c => Assert.Equal(SensorCost.High, c.Cost));
        Assert.All(cores, static c => Assert.Equal(SensorRole.None, c.Role));

        var package = catalog.FindFirst(SensorRole.CpuPackagePower);
        Assert.NotNull(package);
        Assert.Equal(SensorCost.Low, package.Cost);
        Assert.True(snapshot[package].TryGet(out var watts));
        Assert.InRange(watts, 5, 400);

        // Core 0 shares the package's meter, so it comes for free; the other 15 are not read.
        var withValues = cores.Count(c => snapshot[c].TryGet(out _));
        output.WriteLine($"{withValues} of {cores.Length} core sensors have values without a request; average " +
            $"{harness.Status.AverageSampleDuration.TotalMilliseconds:F3} ms per sample");
        Assert.True(withValues <= 1);

        // A newly requested core starts over: its first sample only primes, the next one has a value.
        var core5 = cores.Single(static c => c.Id.Value.EndsWith("/physical-core/5/power", StringComparison.Ordinal));
        using (harness.Sampler.Request(core5.Id))
        {
            harness.Sampler.SampleOnce();
            Assert.False(harness.Store.Capture()[core5].TryGet(out _));
            Thread.Sleep(200);
            harness.Sampler.SampleOnce();
            Assert.True(harness.Store.Capture()[core5].TryGet(out var coreWatts));
            Assert.InRange(coreWatts, 0, 100);
        }
    }

    [WindowsFact]
    public void Warm_samples_do_not_allocate()
    {
        using var harness = new ProviderHarness(new EnergyMeterProvider());
        _ = harness.Run(3, TimeSpan.FromMilliseconds(50));
        var allocated = harness.MeasureAllocations(20, TimeSpan.FromMilliseconds(20));
        output.WriteLine($"package only: average {harness.Status.AverageSampleDuration.TotalMilliseconds:F3} ms, " +
            $"last {harness.Status.LastSampleDuration.TotalMilliseconds:F3} ms, sensors {harness.Status.SensorCount}");
        Assert.Equal(0, allocated);

        var requests = RequestCores(harness);
        _ = harness.Run(2, TimeSpan.FromMilliseconds(50));
        allocated = harness.MeasureAllocations(20, TimeSpan.FromMilliseconds(20));
        output.WriteLine($"with {requests.Count} cores requested: last " +
            $"{harness.Status.LastSampleDuration.TotalMilliseconds:F3} ms");
        requests.ForEach(static r => r.Dispose());
        Assert.Equal(0, allocated);
    }

    private static List<IDisposable> RequestCores(ProviderHarness harness) =>
        [.. harness.Sampler.Catalog.Sensors
            .Where(static s => s.Id.Value.Contains("/physical-core/", StringComparison.Ordinal))
            .Select(s => harness.Sampler.Request(s.Id))];
}
