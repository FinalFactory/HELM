using System.Text;
using Helm.Core.Sensors;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux.Tests.Providers;

public sealed class PressureProviderTests
{
    [Fact]
    public void Captured_pressure_files_are_parsed()
    {
        var content = "some avg10=2.06 avg60=0.44 avg300=0.09 total=33392453\n" +
            "full avg10=2.06 avg60=0.44 avg300=0.09 total=33132116\n";
        Assert.True(PressureProvider.TryParse(Encoding.ASCII.GetBytes(content), out var some, out var full));
        Assert.Equal(33392453UL, some);
        Assert.Equal(33132116UL, full);
    }

    [Fact]
    public void Kernels_before_5_13_have_no_full_line_for_cpu()
    {
        Assert.True(PressureProvider.TryParse("some avg10=0.00 avg60=0.00 avg300=0.00 total=42\n"u8, out var some,
            out var full));
        Assert.Equal(42UL, some);
        Assert.Null(full);
    }

    [Fact]
    public void Content_without_a_some_total_is_rejected() =>
        Assert.False(PressureProvider.TryParse("full avg10=0.00 total=1\n"u8, out _, out _));

    [Fact]
    public void Interval_pressure_is_computed_from_the_cumulative_totals()
    {
        using var tree = new TempTree("desktop");
        using var run = new ProviderRun(new PressureProvider(tree.Options));
        run.Sample();
        Assert.True(double.IsNaN(run.Value("cpu/pressure/some")));

        // 250 ms of the last second some task waited for a CPU; I/O stalled half the time, everything for 1 s.
        tree.Write("proc/pressure/cpu",
            "some avg10=0.01 avg60=0.02 avg300=0.00 total=2086225\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");
        tree.Write("proc/pressure/io",
            "some avg10=2.06 avg60=0.44 avg300=0.09 total=33892453\n" +
            "full avg10=2.06 avg60=0.44 avg300=0.09 total=34132116\n");
        run.Time!.Advance(TimeSpan.FromSeconds(1));
        run.Sample();

        Assert.Equal(25.0, run.Value("cpu/pressure/some"), 9);
        Assert.Equal(0.0, run.Value("memory/pressure/some"), 9);
        Assert.Equal(0.0, run.Value("memory/pressure/full"), 9);
        Assert.Equal(50.0, run.Value("storage/pressure/some"), 9);
        Assert.Equal(100.0, run.Value("storage/pressure/full"), 9);

        // 300 ms over 2 s is 15 %.
        tree.Write("proc/pressure/cpu",
            "some avg10=0.01 avg60=0.02 avg300=0.00 total=2386225\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");
        run.Time.Advance(TimeSpan.FromSeconds(2));
        run.Sample();
        Assert.Equal(15.0, run.Value("cpu/pressure/some"), 9);
    }

    [Fact]
    public void Sensors_attach_to_the_shared_components_and_cpu_has_no_full()
    {
        using var run = new ProviderRun(new PressureProvider(Fixtures.Options("desktop")));
        run.Sample();

        Assert.Equal(SensorKind.Pressure, run.Sensor("cpu/pressure/some").Kind);
        Assert.False(run.Catalog.TryGetSensor(new SensorId("cpu/pressure/full"), out _));
        Assert.Equal(SensorKind.Pressure, run.Sensor("memory/pressure/full").Kind);
        Assert.Equal(SensorKind.Pressure, run.Sensor("storage/pressure/full").Kind);
        Assert.Equal(5, run.Catalog.Sensors.Count);

        var cpu = run.Component("cpu");
        Assert.Equal(ComponentKind.Cpu, cpu.Kind);
        // Reference declaration only: the CPU source names it when it runs too.
        Assert.Equal("CPU", cpu.Name);
        Assert.Equal(ComponentIds.System, cpu.Parent);
        var memory = run.Component("memory");
        Assert.Equal((ComponentKind.Memory, "Memory", ComponentIds.System), (memory.Kind, memory.Name, memory.Parent));
        var storage = run.Component("storage");
        Assert.Equal((ComponentKind.Storage, "Storage", ComponentIds.System),
            (storage.Kind, storage.Name, storage.Parent));
    }

    [Fact]
    public void Missing_pressure_directory_means_no_provider()
    {
        using var tree = new TempTree();
        Assert.Null(PressureProvider.TryCreate(tree.Options));
    }

    [Fact]
    public void Warm_samples_allocate_nothing()
    {
        using var run = new ProviderRun(new PressureProvider(Fixtures.Options("desktop")));
        for (var i = 0; i < 5; i++)
        {
            run.Time!.Advance(TimeSpan.FromSeconds(1));
            run.Sampler.SampleOnce();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            run.Time!.Advance(TimeSpan.FromSeconds(1));
            run.Sampler.SampleOnce();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0.0, run.Value("cpu/pressure/some"), 9);
    }

    [LinuxFact]
    public void Live_pressure_is_a_share_of_the_interval()
    {
        var options = new LinuxPlatformOptions();
        if (!PressureProvider.IsAvailable(options))
        {
            Assert.Fail("This kernel has no readable /proc/pressure; the live test needs PSI.");
        }

        using var run = new ProviderRun(PressureProvider.TryCreate(options)!, TimeProvider.System);
        run.Sample();
        Thread.Sleep(300);
        run.Sample();

        var sensors = run.Catalog.Sensors;
        Assert.Contains(sensors, s => s.Id.Value == "cpu/pressure/some");
        Assert.Contains(sensors, s => s.Id.Value == "memory/pressure/some");
        Assert.Contains(sensors, s => s.Id.Value == "storage/pressure/some");
        foreach (var sensor in sensors)
        {
            var value = run.Value(sensor.Id.Value);
            Assert.InRange(value, 0, 100);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            run.Sampler.SampleOnce();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
