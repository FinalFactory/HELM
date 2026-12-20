using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;

namespace Helm.Platform.MacOS.Tests;

/// <summary>Live checks against the running Mac. Skipped on other operating systems.</summary>
public sealed class MacOSLiveTests
{
    [MacOSFact]
    [SupportedOSPlatform("macos")]
    public void Backend_registers_core_sources_without_diagnostics()
    {
        using var services = PlatformBuilder.Build(new MacOSPlatform());

        // Core sources must register cleanly; informational notices about macOS features without public APIs
        // (per-process GPU/network, hang detection, service control, Login Items) are expected.
        Assert.DoesNotContain(services.Diagnostics, d =>
            d.StartsWith("Host information not available", StringComparison.Ordinal) ||
            d.StartsWith("CPU times not available", StringComparison.Ordinal) ||
            d.StartsWith("Memory statistics not available", StringComparison.Ordinal) ||
            d.StartsWith("Disk statistics not available", StringComparison.Ordinal) ||
            d.StartsWith("Network statistics not available", StringComparison.Ordinal) ||
            d.StartsWith("Processes not available", StringComparison.Ordinal));
        Assert.True(services.Has<ICpuSource>());
        Assert.True(services.Has<IMemorySource>());
        Assert.True(services.Has<IDiskSource>());
        Assert.True(services.Has<INetworkSource>());

        var host = services.Get<IHostInfo>();
        Assert.NotNull(host);
        Assert.StartsWith("macOS ", host.OsName, StringComparison.Ordinal);
        Assert.NotNull(host.BootTime);
        Assert.True(host.BootTime < DateTimeOffset.UtcNow);
    }

    [MacOSFact]
    [SupportedOSPlatform("macos")]
    public void Cpu_times_advance_and_reads_do_not_allocate()
    {
        var cpu = new MacCpuSource();
        Assert.True(cpu.Info.LogicalProcessorCount >= 1);
        Assert.False(string.IsNullOrWhiteSpace(cpu.Info.ModelName));

        var first = new CpuTimes[cpu.Info.LogicalProcessorCount];
        var second = new CpuTimes[first.Length];
        Assert.True(cpu.TryReadTimes(first));
        Thread.Sleep(200);
        Assert.True(cpu.TryReadTimes(second));
        Assert.True(second.Sum(t => (double)t.Total) > first.Sum(t => (double)t.Total));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            cpu.TryReadTimes(second);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [MacOSFact]
    [SupportedOSPlatform("macos")]
    public void Memory_reading_is_consistent_and_allocation_free()
    {
        var memory = new MacMemorySource();
        Assert.True(memory.TryRead(out var reading));
        Assert.True(reading.Total > 0);
        Assert.True(reading.Used > 0 && reading.Used <= reading.Total);
        Assert.Equal(reading.Total - reading.Used, reading.Available);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            memory.TryRead(out _);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [MacOSFact]
    [SupportedOSPlatform("macos")]
    public void Disk_and_network_reads_are_allocation_free()
    {
        using var disks = new Storage.MacDiskSource();
        var network = new Network.MacNetworkSource();
        Assert.Contains(disks.Disks, d => d.Key == "disk0");
        Assert.Contains(network.Interfaces, i => i.Key == "lo0" && i.Kind == NetworkInterfaceKind.Loopback);
        // The unrounded 64-bit interface MIB must be readable by an ordinary process.
        Assert.Equal(Network.InterfaceListFormat.InterfaceMib, network.Format);

        var diskCounters = new DiskCounters[disks.Disks.Count];
        var networkCounters = new NetworkCounters[network.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, disks.Read(diskCounters));
        Assert.Equal(DeviceReadStatus.Ok, network.Read(networkCounters));
        Assert.Contains(diskCounters, c => c.ReadBytes > 0);
        var loopback = network.Interfaces.ToList().FindIndex(i => i.Key == "lo0");
        Assert.True(networkCounters[loopback].ReceivedPackets > 0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            disks.Read(diskCounters);
            network.Read(networkCounters);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [MacOSFact]
    [SupportedOSPlatform("macos")]
    public void Thermal_pressure_is_a_known_level()
    {
        using var provider = Power.MacThermalPressureProvider.TryCreate("test-host");
        Assert.NotNull(provider);

        var id = new SensorId("system/macos/thermal-pressure");
        var sink = new ValueSink(id);
        using var sampler = new SensorSampler([provider]);
        sampler.AddSink(sink);
        sampler.SampleOnce();

        Assert.True(sampler.Catalog.TryGetSensor(id, out var sensor));
        Assert.Equal(SensorKind.Count, sensor.Kind);
        Assert.True(sink.Last.TryGet(out var level));
        Assert.InRange(level, 0, Power.MacThermalPressureProvider.MaxLevel);
    }

    private sealed class ValueSink(SensorId id) : ISampleSink
    {
        public SensorValue Last { get; private set; } = SensorValue.Unavailable;

        public void OnSample(in SampleFrame frame) => Last = frame.Get(id);
    }
}
