using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.Linux.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Linux.Tests.Sources;

/// <summary>Reads the real procfs and sysfs of the machine (or container) the tests run on.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSourcesLiveTests(ITestOutputHelper output)
{
    private static readonly LinuxPlatformOptions Live = new();

    [LinuxFact]
    public void Cpu_source_reads_plausible_times()
    {
        using var source = LinuxCpuSource.TryCreate(Live);

        Assert.NotNull(source);
        var info = source.Info;
        // ProcessorCount honours affinity and cgroup limits, so it can only be smaller.
        Assert.InRange(info.LogicalProcessorCount, Environment.ProcessorCount, 8192);
        Assert.False(string.IsNullOrWhiteSpace(info.ModelName));
        Assert.InRange(info.PhysicalCoreCount, 0, info.LogicalProcessorCount);

        var first = new CpuTimes[info.LogicalProcessorCount];
        var second = new CpuTimes[info.LogicalProcessorCount];
        Assert.True(source.TryReadTimes(first));
        Thread.Sleep(100);
        Assert.True(source.TryReadTimes(second));
        Assert.True(first.Count(t => t.Total > 0) >= Environment.ProcessorCount);
        for (var i = 0; i < first.Length; i++)
        {
            Assert.True(second[i].Total >= first[i].Total, $"cpu index {i} went backwards");
        }
    }

    [LinuxFact]
    public void Frequency_source_is_absent_or_plausible()
    {
        using var cpu = LinuxCpuSource.TryCreate(Live);
        Assert.NotNull(cpu);
        using var source = LinuxCpuFrequencySource.TryCreate(Live, cpu.CpuNumbers);
        if (source is null)
        {
            return; // No cpufreq driver (VM, container on WSL2): allowed, and registration reports it.
        }

        var hertz = new double[cpu.Info.LogicalProcessorCount];
        Assert.True(source.TryReadFrequencies(hertz));
        Assert.All(hertz.Where(double.IsFinite), h => Assert.InRange(h, 1e7, 1e10));
    }

    [LinuxFact]
    public void Memory_source_reads_plausible_values()
    {
        using var source = LinuxMemorySource.TryCreate(Live);

        Assert.NotNull(source);
        Assert.True(source.TryRead(out var reading));
        Assert.InRange(reading.Total, 64UL << 20, 64UL << 40);
        if ((source.SupportedFields & MemoryFields.Available) != 0)
        {
            Assert.InRange(reading.Available, 1UL, reading.Total);
        }

        Assert.InRange(reading.SwapUsed, 0UL, reading.SwapTotal);
        Assert.True(reading.CommitTotal > 0);
    }

    [LinuxFact]
    public void Disk_source_reads_every_listed_disk()
    {
        using var source = LinuxDiskSource.TryCreate(Live);

        Assert.NotNull(source);
        Assert.All(source.Disks, d => Assert.True(d.CapacityBytes > 0));
        Assert.DoesNotContain(source.Disks, d => d.Key.StartsWith("loop", StringComparison.Ordinal));
        var counters = new DiskCounters[source.Disks.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
    }

    [LinuxFact]
    public void Network_source_lists_loopback_and_reads_counters()
    {
        using var source = LinuxNetworkSource.TryCreate(Live);

        Assert.NotNull(source);
        Assert.Contains(source.Interfaces, i => i.Kind == NetworkInterfaceKind.Loopback && !i.CountsTowardTotal);
        Assert.Contains(source.Interfaces, i => i.CountsTowardTotal);
        var counters = new NetworkCounters[source.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
    }

    [LinuxFact]
    public void Link_speed_refresh_cost_is_measured()
    {
        // The speed attribute takes the RTNL lock and asks the driver on every read, which is why the source re-reads
        // it only every few seconds. This records what one refresh costs here.
        using var source = LinuxNetworkSource.TryCreate(Live);
        Assert.NotNull(source);
        source.LinkSpeedRefreshInterval = TimeSpan.Zero;
        var counters = new NetworkCounters[source.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));

        source.LinkSpeedRefreshInterval = TimeSpan.MaxValue;
        var withoutRefresh = Time(() => source.Read(counters));
        source.LinkSpeedRefreshInterval = TimeSpan.Zero;
        var withRefresh = Time(() => source.Read(counters));

        output.WriteLine($"{source.Interfaces.Count} interfaces: read {withoutRefresh.TotalMicroseconds:F1} µs, " +
            $"read + speed refresh {withRefresh.TotalMicroseconds:F1} µs");
        Assert.Equal(0, Allocations.Measure(() => source.Read(counters)));

        static TimeSpan Time(Action read)
        {
            const int iterations = 2000;
            read();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (var i = 0; i < iterations; i++)
            {
                read();
            }

            return System.Diagnostics.Stopwatch.GetElapsedTime(start) / iterations;
        }
    }

    [LinuxFact]
    public void Host_info_matches_the_runtime()
    {
        var host = LinuxHostInfo.Create(Live);

        Assert.Equal(Environment.MachineName, host.HostName);
        Assert.False(string.IsNullOrWhiteSpace(host.OsName));
        Assert.Equal(Environment.OSVersion.Version.Major,
            int.Parse(host.OsVersion.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(host.BootTime);
        Assert.InRange(host.BootTime.Value, DateTimeOffset.UtcNow.AddYears(-2), DateTimeOffset.UtcNow);
    }

    [LinuxFact]
    public void Warm_reads_of_every_source_do_not_allocate()
    {
        using var cpu = LinuxCpuSource.TryCreate(Live);
        using var memory = LinuxMemorySource.TryCreate(Live);
        using var disk = LinuxDiskSource.TryCreate(Live);
        using var network = LinuxNetworkSource.TryCreate(Live);
        Assert.NotNull(cpu);
        Assert.NotNull(memory);
        Assert.NotNull(disk);
        Assert.NotNull(network);
        using var frequency = LinuxCpuFrequencySource.TryCreate(Live, cpu.CpuNumbers);
        var times = new CpuTimes[cpu.Info.LogicalProcessorCount];
        var hertz = new double[cpu.Info.LogicalProcessorCount];
        var diskCounters = new DiskCounters[disk.Disks.Count];
        var networkCounters = new NetworkCounters[network.Interfaces.Count];

        Assert.Equal(0, Allocations.Measure(() => cpu.TryReadTimes(times)));
        Assert.Equal(0, Allocations.Measure(() => memory.TryRead(out _)));
        Assert.Equal(0, Allocations.Measure(() => disk.Read(diskCounters)));
        Assert.Equal(0, Allocations.Measure(() => network.Read(networkCounters)));
        if (frequency is not null)
        {
            Assert.Equal(0, Allocations.Measure(() => frequency.TryReadFrequencies(hertz)));
        }
    }

    [LinuxFact]
    public void Platform_produces_cpu_memory_and_network_values_after_two_samples()
    {
        using var services = PlatformBuilder.Build(new LinuxPlatform());
        Assert.True(services.Has<ICpuSource>());
        Assert.True(services.Has<IMemorySource>());
        Assert.True(services.Has<INetworkSource>());
        Assert.True(services.Has<IDiskSource>());
        Assert.True(services.Has<IHostInfo>());
        var sink = new RoleSink();
        using var sampler = new SensorSampler(services.CreateSensorProviders());
        sampler.AddSink(sink);

        sampler.SampleOnce();
        Thread.Sleep(500);
        sampler.SampleOnce();

        foreach (var (role, value) in sink.Values)
        {
            output.WriteLine($"{role} = {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        foreach (var diagnostic in services.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        Assert.InRange(sink.Values[SensorRole.CpuTotalUtilization], 0, 100);
        Assert.InRange(sink.Values[SensorRole.MemoryUsed], 1, double.MaxValue);
        Assert.InRange(sink.Values[SensorRole.NetworkTotalReceiveRate], 0, 1e11);
        Assert.InRange(sink.Values[SensorRole.CpuCoreUtilization], 0, 100);
        Assert.InRange(sink.Values[SensorRole.MemoryUtilization], 0, 100);
    }
}
