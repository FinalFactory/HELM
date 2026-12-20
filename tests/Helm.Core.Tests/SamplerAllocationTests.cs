using System.Globalization;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests;

/// <summary>
/// A tick must allocate nothing (AGENTS.md goal 2). Measured with the per-thread allocation counter, which other
/// tests running in parallel on other threads do not affect.
/// </summary>
public sealed class SamplerAllocationTests
{
    private const int WarmUpTicks = 200;
    private const int MeasuredTicks = 100;

    [Fact]
    public void Sample_once_with_three_providers_of_fifty_sensors_and_a_snapshot_store_allocates_nothing()
    {
        var time = new FakeTimeProvider();
        using var sampler = new SensorSampler(
            [new LeanProvider("a", 50), new LeanProvider("b", 50), new LeanProvider("c", 50)], null, time);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);
        store.Updated += static () => { };

        var allocated = MeasureTicks(sampler, time);

        Assert.Equal(150, sampler.Catalog.Sensors.Count);
        Assert.Equal(WarmUpTicks + MeasuredTicks, store.Capture().Sequence);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Sample_once_with_throttled_and_on_demand_providers_allocates_nothing()
    {
        var time = new FakeTimeProvider();
        var throttled = new LeanProvider("slow", 20) { MinimumInterval = TimeSpan.FromSeconds(2) };
        var onDemand = new LeanProvider("demand", 20, SensorCost.High);
        var mixed = new LeanProvider("mixed", 20, SensorCost.High, firstLow: true);
        using var sampler = new SensorSampler([throttled, onDemand, mixed], null, time);
        sampler.AddSink(new SensorSnapshotStore());
        using var request = sampler.Request(new SensorId("mixed/s5"));

        var allocated = MeasureTicks(sampler, time);

        Assert.Equal(0, onDemand.SampleCount);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Sample_once_with_the_standard_providers_allocates_nothing()
    {
        var time = new FakeTimeProvider();
        const int cpus = 32;
        var cpu = new FakeCpuSource(cpus, packages: [.. Enumerable.Range(0, cpus).Select(i => i / 16)]);
        var frequency = new FakeCpuFrequencySource(cpus);
        frequency.Hertz.AsSpan().Fill(4.2e9);
        var memory = new FakeMemorySource((MemoryFields)0xFF)
        {
            Reading = new MemoryReading { Total = 64UL << 30, Available = 40UL << 30, Used = 20UL << 30 },
        };
        var disks = new FakeDiskSource(DiskCounterFields.Bytes | DiskCounterFields.Operations |
            DiskCounterFields.BusyTime, [.. Enumerable.Range(0, 4).Select(i =>
                new DiskInfo($"disk{i}", $"Disk {i}", "Model", 1UL << 40, i != 3))]);
        var network = new FakeNetworkSource(NetworkCounterFields.Bytes | NetworkCounterFields.Packets,
            [.. Enumerable.Range(0, 4).Select(i => new NetworkInterfaceInfo($"eth{i}", $"Ethernet {i}", null,
                NetworkInterfaceKind.Ethernet, 1_000_000_000, i != 3))]);
        using var sampler = new SensorSampler([
            new CpuSensorProvider(cpu, frequency),
            new MemorySensorProvider(memory),
            new DiskSensorProvider(disks),
            new NetworkSensorProvider(network),
        ], null, time);
        sampler.AddSink(new SensorSnapshotStore());

        var allocated = MeasureTicks(sampler, time, () =>
        {
            for (var i = 0; i < cpus; i++)
            {
                cpu.Times[i].User += 30;
                cpu.Times[i].System += 10;
                cpu.Times[i].Idle += 60;
            }

            for (var i = 0; i < disks.Counters.Length; i++)
            {
                disks.Counters[i].ReadBytes += 4096;
                disks.Counters[i].BusyTicks += 1000;
            }

            for (var i = 0; i < network.Counters.Length; i++)
            {
                network.Counters[i].ReceivedBytes += 1500;
                network.Counters[i].SentPackets += 1;
            }
        });

        Assert.All(sampler.GetProviderStatuses(), s => Assert.Equal(ProviderState.Active, s.State));
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Ticks_after_topology_changes_allocate_nothing()
    {
        var time = new FakeTimeProvider();
        const DiskCounterFields diskFields =
            DiskCounterFields.Bytes | DiskCounterFields.Operations | DiskCounterFields.BusyTime;
        var disk0 = new DiskInfo("disk0", "Disk 0", "Model", 1UL << 40, true);
        var disk1 = new DiskInfo("disk1", "Disk 1", "Model", 1UL << 40, true);
        var usb = new DiskInfo("sdx", "USB", null, null, true);
        var disks = new FakeDiskSource(diskFields, disk0, disk1);
        var eth = new NetworkInterfaceInfo("eth0", "Ethernet", null, NetworkInterfaceKind.Ethernet, 1_000_000_000, true);
        var veth = new NetworkInterfaceInfo("veth0", "veth0", null, NetworkInterfaceKind.Virtual, null, false);
        var network = new FakeNetworkSource(NetworkCounterFields.Bytes | NetworkCounterFields.Packets |
            NetworkCounterFields.LinkSpeed, eth);
        // Same layout after its change: rediscovered, but no catalog rebuild.
        var sameLayout = new LeanProvider("same", 10);
        // Hotplug-capable provider with no hardware: sampled at its interval with zero sensors.
        var empty = new LeanProvider("empty", 0) { MinimumInterval = TimeSpan.FromSeconds(5) };
        using var sampler = new SensorSampler([
            new DiskSensorProvider(disks),
            new NetworkSensorProvider(network),
            sameLayout,
            empty,
        ], null, time);
        sampler.AddSink(new SensorSnapshotStore());

        void BumpCounters()
        {
            for (var i = 0; i < disks.Counters.Length; i++)
            {
                disks.Counters[i].ReadBytes += 4096;
                disks.Counters[i].WriteOperations += 1;
                disks.Counters[i].BusyTicks += 1000;
            }

            for (var i = 0; i < network.Counters.Length; i++)
            {
                network.Counters[i].ReceivedBytes += 1500;
                network.Counters[i].SentPackets += 1;
                network.Counters[i].LinkSpeedBitsPerSecond = 1_000_000_000;
            }
        }

        for (var i = 0; i < 20; i++)
        {
            BumpCounters();
            time.AdvanceSeconds(1);
            sampler.SampleOnce();
        }

        // One tick with a disk hotplug, a container interface and a same-layout change; it may allocate.
        disks.PendingDisks = [disk0, usb, disk1];
        network.PendingInterfaces = [eth, veth];
        sameLayout.ChangeTopologyOnce = true;
        BumpCounters();
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        Assert.Equal(2, sampler.Catalog.Version);
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId("storage/sdx/read"), out _));
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId("net/veth0/receive"), out _));

        // Every following tick where nothing changes allocates nothing.
        var allocated = MeasureTicks(sampler, time, BumpCounters);

        Assert.Equal(2, sampler.Catalog.Version);
        Assert.Equal(2, sameLayout.DiscoverCount);
        Assert.True(empty.SampleCount > MeasuredTicks / 6, $"Empty provider sampled {empty.SampleCount} times.");
        Assert.All(sampler.GetProviderStatuses(), s => Assert.Equal(ProviderState.Active, s.State));
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Measurement_detects_an_allocating_sink()
    {
        var time = new FakeTimeProvider();
        using var sampler = new SensorSampler([new LeanProvider("a", 5)], null, time);
        sampler.AddSink(new RecordingSink());

        var allocated = MeasureTicks(sampler, time);

        // Proves the zero results above are real measurements: copying 5 values per tick must show up.
        Assert.True(allocated >= MeasuredTicks * 5 * sizeof(double), $"Measured only {allocated} bytes.");
    }

    private static long MeasureTicks(SensorSampler sampler, FakeTimeProvider time, Action? beforeTick = null)
    {
        for (var i = 0; i < WarmUpTicks; i++)
        {
            beforeTick?.Invoke();
            time.AdvanceSeconds(1);
            sampler.SampleOnce();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredTicks; i++)
        {
            beforeTick?.Invoke();
            time.AdvanceSeconds(1);
            sampler.SampleOnce();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>Writes every sensor each tick without allocating.</summary>
    private sealed class LeanProvider(string name, int count, SensorCost cost = SensorCost.Low, bool firstLow = false)
        : ISensorProvider
    {
        private SensorHandle[] _handles = [];
        private double _value;

        public string Name => name;

        public TimeSpan MinimumInterval { get; init; }

        public int SampleCount { get; private set; }

        public int DiscoverCount { get; private set; }

        /// <summary>The next sample reports <see cref="SampleStatus.TopologyChanged"/>, then sampling continues.</summary>
        public bool ChangeTopologyOnce { get; set; }

        public void Discover(ISensorRegistrar registrar)
        {
            DiscoverCount++;
            registrar.AddComponent(new ComponentInfo(new ComponentId(name), ComponentKind.Other, name));
            _handles = new SensorHandle[count];
            for (var i = 0; i < count; i++)
            {
                var sensorCost = firstLow && i == 0 ? SensorCost.Low : cost;
                _handles[i] = registrar.AddSensor(new SensorInfo(new ComponentId(name),
                    string.Create(CultureInfo.InvariantCulture, $"s{i}"),
                    string.Create(CultureInfo.InvariantCulture, $"Sensor {i}"), SensorKind.Count,
                    Cost: sensorCost));
            }
        }

        public SampleStatus Sample(SensorWriter writer, in SampleContext context)
        {
            SampleCount++;
            if (ChangeTopologyOnce)
            {
                ChangeTopologyOnce = false;
                return SampleStatus.TopologyChanged;
            }

            _value++;
            foreach (var handle in _handles)
            {
                if (writer.IsActive(handle))
                {
                    writer.Set(handle, _value);
                }
            }

            return SampleStatus.Ok;
        }

        public void Dispose()
        {
        }
    }
}
