using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests;

public sealed class CpuSensorProviderTests
{
    private const double Precision = 1e-9;

    [Fact]
    public void Declares_total_breakdown_and_per_core_sensors_with_standard_ids()
    {
        var source = new FakeCpuSource(4);
        var harness = new ProviderHarness(new CpuSensorProvider(source));

        Assert.Equal([
            "cpu/utilization", "cpu/user", "cpu/system", "cpu/iowait", "cpu/irq", "cpu/softirq", "cpu/steal",
            "cpu/0/core/0/utilization", "cpu/0/core/1/utilization", "cpu/0/core/2/utilization",
            "cpu/0/core/3/utilization",
        ], harness.Ids);
        Assert.Equal(SensorRole.CpuTotalUtilization, harness.Info("cpu/utilization").Role);
        Assert.Equal(SensorRole.CpuCoreUtilization, harness.Info("cpu/0/core/3/utilization").Role);
        Assert.Equal("Core 3", harness.Info("cpu/0/core/3/utilization").Name);
        Assert.Equal(SensorRole.None, harness.Info("cpu/user").Role);
        Assert.All(harness.Ids, id => Assert.Equal(SensorKind.Utilization, harness.Info(id).Kind));

        var cpu = harness.Component("cpu");
        Assert.Equal(ComponentKind.Cpu, cpu.Kind);
        Assert.Equal("Test CPU", cpu.Name);
        Assert.Equal(ComponentIds.System, cpu.Parent);
        Assert.Equal("Test CPU", cpu.Properties!["model"]);
        Assert.Equal("TestVendor", cpu.Properties["vendor"]);
        Assert.Equal("4", cpu.Properties["logical-processors"]);
        Assert.Equal("2", cpu.Properties["physical-cores"]);
        var package = harness.Component("cpu/0");
        Assert.Equal(ComponentKind.CpuPackage, package.Kind);
        Assert.Equal("Test CPU", package.Name);
        Assert.Equal(ComponentIds.Cpu, package.Parent);
    }

    [Fact]
    public void Missing_model_vendor_and_core_count_are_not_invented()
    {
        var source = new FakeCpuSource(2) { Info = new CpuInfo(" ", "", 2, 0) };
        var harness = new ProviderHarness(new CpuSensorProvider(source));

        var cpu = harness.Component("cpu");
        Assert.Equal("CPU", cpu.Name);
        Assert.False(cpu.Properties!.ContainsKey("vendor"));
        Assert.False(cpu.Properties.ContainsKey("physical-cores"));
    }

    [Fact]
    public void Per_core_total_and_breakdown_utilization_are_exact()
    {
        var source = new FakeCpuSource(2);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        source.Times[0] = new CpuTimes { User = 100, Idle = 100 };
        source.Times[1] = new CpuTimes { User = 50, Idle = 150 };
        Assert.Equal(SampleStatus.Ok, harness.Prime());
        Assert.True(double.IsNaN(harness["cpu/utilization"]));
        Assert.True(double.IsNaN(harness["cpu/0/core/0/utilization"]));

        // Core 0: 100 units, 50 busy (user 30, nice 10, system 10), idle 40 + iowait 10.
        Add(ref source.Times[0], user: 30, nice: 10, system: 10, idle: 40, ioWait: 10);
        // Core 1: 100 units, 20 busy (user 10, irq 4, softirq 4, steal 2), idle 80.
        Add(ref source.Times[1], user: 10, idle: 80, irq: 4, softIrq: 4, steal: 2);
        Assert.Equal(SampleStatus.Ok, harness.SampleSeconds(1));

        Assert.Equal(50, harness["cpu/0/core/0/utilization"], Precision);
        Assert.Equal(20, harness["cpu/0/core/1/utilization"], Precision);
        Assert.Equal(35, harness["cpu/utilization"], Precision);
        Assert.Equal(25, harness["cpu/user"], Precision); // (user 40 + nice 10) / 200
        Assert.Equal(5, harness["cpu/system"], Precision);
        Assert.Equal(5, harness["cpu/iowait"], Precision);
        Assert.Equal(2, harness["cpu/irq"], Precision);
        Assert.Equal(2, harness["cpu/softirq"], Precision);
        Assert.Equal(1, harness["cpu/steal"], Precision);
    }

    [Fact]
    public void Offline_core_reported_as_zeros_is_excluded_from_totals()
    {
        var source = new FakeCpuSource(3);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        source.Times[0] = new CpuTimes { User = 100, Idle = 100 };
        source.Times[1] = new CpuTimes { User = 100, Idle = 100 };
        harness.Prime();

        Add(ref source.Times[0], user: 50, idle: 50);
        Add(ref source.Times[1], user: 10, idle: 90);
        harness.SampleSeconds(1);

        Assert.True(double.IsNaN(harness["cpu/0/core/2/utilization"]));
        Assert.Equal(30, harness["cpu/utilization"], Precision);
        Assert.Equal(30, harness["cpu/user"], Precision);
    }

    [Fact]
    public void Counter_going_backwards_makes_only_that_core_unavailable()
    {
        var source = new FakeCpuSource(2);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        source.Times[0] = new CpuTimes { User = 100, Idle = 100 };
        source.Times[1] = new CpuTimes { User = 100, Idle = 100 };
        harness.Prime();

        Add(ref source.Times[0], user: 25, idle: 75);
        source.Times[1] = new CpuTimes { User = 200, Idle = 50 };
        harness.SampleSeconds(1);

        Assert.Equal(25, harness["cpu/0/core/0/utilization"], Precision);
        Assert.True(double.IsNaN(harness["cpu/0/core/1/utilization"]));
        Assert.Equal(25, harness["cpu/utilization"], Precision);

        // The backwards reading becomes the new base, so the core is back on the next sample.
        Add(ref source.Times[1], user: 50, idle: 50);
        Add(ref source.Times[0], user: 50, idle: 50);
        harness.SampleSeconds(1);
        Assert.Equal(50, harness["cpu/0/core/1/utilization"], Precision);
    }

    /// <summary>
    /// <see cref="ICpuSource"/> writes an offline processor as zeros. When it comes back, its counters are the
    /// cumulative times since boot, so the delta from the zero reading spans the whole uptime: it must not be
    /// shown as this interval's utilization, nor dominate the total.
    /// </summary>
    [Fact]
    public void Core_coming_back_online_is_not_reported_with_since_boot_times()
    {
        var source = new FakeCpuSource(2);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        source.Times[0] = new CpuTimes { User = 100, Idle = 100 };
        harness.Prime();

        Add(ref source.Times[0], user: 10, idle: 90);
        source.Times[1] = new CpuTimes { User = 9_000_000, Idle = 1_000_000 };
        harness.SampleSeconds(1);

        Assert.True(double.IsNaN(harness["cpu/0/core/1/utilization"]),
            $"core 1 reported {harness["cpu/0/core/1/utilization"]} % from since-boot counters");
        Assert.Equal(10, harness["cpu/utilization"], Precision);
    }

    [Fact]
    public void No_time_passed_on_any_core_leaves_everything_unavailable()
    {
        var source = new FakeCpuSource(2);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        source.Times[0] = new CpuTimes { User = 100, Idle = 100 };
        source.Times[1] = new CpuTimes { User = 100, Idle = 100 };
        harness.Prime();

        harness.SampleSeconds(1);

        Assert.True(double.IsNaN(harness["cpu/utilization"]));
        Assert.True(double.IsNaN(harness["cpu/user"]));
        Assert.True(double.IsNaN(harness["cpu/0/core/0/utilization"]));
    }

    [Fact]
    public void First_sample_after_a_gap_primes_again()
    {
        var source = new FakeCpuSource(1);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        source.Times[0] = new CpuTimes { User = 100, Idle = 100 };
        harness.Prime();
        Add(ref source.Times[0], user: 100);
        harness.SampleSeconds(1);
        Assert.Equal(100, harness["cpu/utilization"], Precision);

        Add(ref source.Times[0], idle: 1_000);
        harness.Prime();
        Assert.True(double.IsNaN(harness["cpu/utilization"]));

        Add(ref source.Times[0], user: 40, idle: 60);
        harness.SampleSeconds(1);
        Assert.Equal(40, harness["cpu/utilization"], Precision);
    }

    [Fact]
    public void Read_failure_reports_failed()
    {
        var source = new FakeCpuSource(1) { Fail = true };
        var harness = new ProviderHarness(new CpuSensorProvider(source));

        Assert.Equal(SampleStatus.Failed, harness.Prime());
    }

    [Fact]
    public void Breakdown_contains_only_supported_fields()
    {
        var source = new FakeCpuSource(1, CpuTimeFields.User | CpuTimeFields.System | CpuTimeFields.Idle);
        var harness = new ProviderHarness(new CpuSensorProvider(source));

        Assert.True(harness.Has("cpu/user"));
        Assert.True(harness.Has("cpu/system"));
        Assert.False(harness.Has("cpu/iowait"));
        Assert.False(harness.Has("cpu/irq"));
        Assert.False(harness.Has("cpu/softirq"));
        Assert.False(harness.Has("cpu/steal"));
    }

    [Fact]
    public void User_share_needs_only_one_of_user_or_nice()
    {
        var source = new FakeCpuSource(1, CpuTimeFields.Nice | CpuTimeFields.Idle);
        var harness = new ProviderHarness(new CpuSensorProvider(source));

        Assert.True(harness.Has("cpu/user"));
        Assert.False(harness.Has("cpu/system"));
    }

    [Fact]
    public void Breakdown_requires_idle()
    {
        var source = new FakeCpuSource(1, CpuTimeFields.User | CpuTimeFields.System | CpuTimeFields.IoWait);
        var harness = new ProviderHarness(new CpuSensorProvider(source));

        Assert.Equal(["cpu/utilization", "cpu/0/core/0/utilization"], harness.Ids);
    }

    [Fact]
    public void Without_a_frequency_source_no_clock_sensors_are_declared()
    {
        var harness = new ProviderHarness(new CpuSensorProvider(new FakeCpuSource(2)));

        Assert.DoesNotContain(harness.Ids, id => id.EndsWith("clock", StringComparison.Ordinal));
    }

    [Fact]
    public void Frequency_sensors_report_per_core_clock_and_average_ignoring_unknown_cores()
    {
        var source = new FakeCpuSource(3);
        var frequency = new FakeCpuFrequencySource(3);
        var harness = new ProviderHarness(new CpuSensorProvider(source, frequency));
        frequency.Hertz[0] = 4.0e9;
        frequency.Hertz[1] = double.NaN;
        frequency.Hertz[2] = 5.0e9;

        harness.Prime();

        Assert.Equal(4.0e9, harness["cpu/0/core/0/clock"]);
        Assert.True(double.IsNaN(harness["cpu/0/core/1/clock"]));
        Assert.Equal(5.0e9, harness["cpu/0/core/2/clock"]);
        Assert.Equal(4.5e9, harness["cpu/clock"]);
        Assert.Equal(SensorRole.CpuAverageClock, harness.Info("cpu/clock").Role);
        Assert.Equal(SensorRole.CpuCoreClock, harness.Info("cpu/0/core/2/clock").Role);
        Assert.Equal(SensorKind.Clock, harness.Info("cpu/clock").Kind);
        Assert.Equal("Core 2 clock", harness.Info("cpu/0/core/2/clock").Name);
    }

    [Fact]
    public void Average_clock_is_unavailable_when_no_core_clock_is_known()
    {
        var frequency = new FakeCpuFrequencySource(2);
        frequency.Hertz.AsSpan().Fill(double.NaN);
        var harness = new ProviderHarness(new CpuSensorProvider(new FakeCpuSource(2), frequency));

        harness.Prime();

        Assert.True(double.IsNaN(harness["cpu/clock"]));
    }

    [Fact]
    public void Frequency_read_failure_leaves_clocks_unavailable_but_utilization_works()
    {
        var source = new FakeCpuSource(1);
        var frequency = new FakeCpuFrequencySource(1) { Fail = true };
        var harness = new ProviderHarness(new CpuSensorProvider(source, frequency));
        source.Times[0] = new CpuTimes { User = 1, Idle = 1 };
        harness.Prime();
        Add(ref source.Times[0], user: 1, idle: 3);

        Assert.Equal(SampleStatus.Ok, harness.SampleSeconds(1));

        Assert.True(double.IsNaN(harness["cpu/clock"]));
        Assert.True(double.IsNaN(harness["cpu/0/core/0/clock"]));
        Assert.Equal(25, harness["cpu/utilization"], Precision);
    }

    [Fact]
    public void Multi_package_machines_put_per_core_sensors_on_their_package()
    {
        var source = new FakeCpuSource(4, packages: [0, 0, 1, 1]);
        var harness = new ProviderHarness(new CpuSensorProvider(source, new FakeCpuFrequencySource(4)));

        Assert.Equal(["cpu", "cpu/0", "cpu/1"], harness.Components.Select(c => c.Id.Value));
        Assert.Equal("Test CPU #0", harness.Component("cpu/0").Name);
        Assert.Equal("Test CPU #1", harness.Component("cpu/1").Name);
        Assert.Equal(ComponentIds.Cpu, harness.Component("cpu/1").Parent);
        Assert.True(harness.Has("cpu/0/core/1/utilization"));
        Assert.True(harness.Has("cpu/1/core/2/utilization"));
        Assert.True(harness.Has("cpu/1/core/3/clock"));
        Assert.False(harness.Has("cpu/0/core/2/utilization"));
        Assert.Equal(ComponentIds.CpuPackage(1), harness.Info("cpu/1/core/3/utilization").Component);
    }

    [Fact]
    public void Rediscovery_starts_from_scratch()
    {
        var source = new FakeCpuSource(2);
        var harness = new ProviderHarness(new CpuSensorProvider(source));
        var first = harness.Ids.ToArray();

        harness.Discover();

        Assert.Equal(first, harness.Ids);
    }

    [Fact]
    public void Zero_logical_processors_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CpuSensorProvider(new FakeCpuSource(0)));
        Assert.Throws<ArgumentNullException>(() => new CpuSensorProvider(null!));
    }

    [Fact]
    public void Cpu_info_package_mapping()
    {
        var single = new CpuInfo("x", "", 4, 2);
        var dual = new CpuInfo("x", "", 4, 2, [0, 1, 0, 1]);

        Assert.Equal(1, single.PackageCount);
        Assert.Equal(0, single.GetPackage(3));
        Assert.Equal(2, dual.PackageCount);
        Assert.Equal(1, dual.GetPackage(3));
        Assert.Equal(0, dual.GetPackage(10));
    }

    private static void Add(ref CpuTimes times, ulong user = 0, ulong nice = 0, ulong system = 0, ulong idle = 0,
        ulong ioWait = 0, ulong irq = 0, ulong softIrq = 0, ulong steal = 0)
    {
        times.User += user;
        times.Nice += nice;
        times.System += system;
        times.Idle += idle;
        times.IoWait += ioWait;
        times.Irq += irq;
        times.SoftIrq += softIrq;
        times.Steal += steal;
    }
}

public sealed class CpuMathTests
{
    [Fact]
    public void Try_delta_subtracts_every_field()
    {
        var previous = new CpuTimes
        {
            User = 1, Nice = 2, System = 3, Idle = 4, IoWait = 5, Irq = 6, SoftIrq = 7, Steal = 8,
        };
        var current = new CpuTimes
        {
            User = 11, Nice = 22, System = 33, Idle = 44, IoWait = 55, Irq = 66, SoftIrq = 77, Steal = 88,
        };

        Assert.True(CpuMath.TryDelta(previous, current, out var delta));

        Assert.Equal(new CpuTimes
        {
            User = 10, Nice = 20, System = 30, Idle = 40, IoWait = 50, Irq = 60, SoftIrq = 70, Steal = 80,
        }, delta);
        Assert.Equal(360UL, delta.Total);
        Assert.Equal(90UL, delta.IdleTotal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Try_delta_fails_when_any_counter_goes_backwards(int field)
    {
        var previous = Uniform(10);
        var current = Uniform(20);
        switch (field)
        {
            case 0: current.User = 5; break;
            case 1: current.Nice = 5; break;
            case 2: current.System = 5; break;
            case 3: current.Idle = 5; break;
            case 4: current.IoWait = 5; break;
            case 5: current.Irq = 5; break;
            case 6: current.SoftIrq = 5; break;
            default: current.Steal = 5; break;
        }

        Assert.False(CpuMath.TryDelta(previous, current, out _));
    }

    [Fact]
    public void Try_delta_fails_when_no_time_passed()
    {
        var times = new CpuTimes { User = 10, Idle = 10 };

        Assert.False(CpuMath.TryDelta(times, times, out _));
    }

    [Fact]
    public void Utilization_counts_iowait_as_idle()
    {
        Assert.Equal(25, CpuMath.Utilization(new CpuTimes { User = 20, System = 5, Idle = 50, IoWait = 25 }));
        Assert.Equal(100, CpuMath.Utilization(new CpuTimes { User = 1 }));
        Assert.Equal(0, CpuMath.Utilization(new CpuTimes { Idle = 1 }));
        Assert.True(double.IsNaN(CpuMath.Utilization(default)));
    }

    [Fact]
    public void Share_is_percent_of_the_interval()
    {
        var delta = new CpuTimes { User = 30, Steal = 10, Idle = 60 };

        Assert.Equal(10, CpuMath.Share(delta, static t => t.Steal));
        Assert.True(double.IsNaN(CpuMath.Share(default, static t => t.Steal)));
        Assert.Throws<ArgumentNullException>(() => CpuMath.Share(delta, null!));
    }

    [Fact]
    public void Accumulate_adds_every_field()
    {
        var sum = new CpuTimes { User = 1, Idle = 1 };
        CpuMath.Accumulate(ref sum, new CpuTimes
        {
            User = 1, Nice = 2, System = 3, Idle = 4, IoWait = 5, Irq = 6, SoftIrq = 7, Steal = 8,
        });

        Assert.Equal(new CpuTimes
        {
            User = 2, Nice = 2, System = 3, Idle = 5, IoWait = 5, Irq = 6, SoftIrq = 7, Steal = 8,
        }, sum);
    }

    private static CpuTimes Uniform(ulong value) => new()
    {
        User = value, Nice = value, System = value, Idle = value,
        IoWait = value, Irq = value, SoftIrq = value, Steal = value,
    };
}
