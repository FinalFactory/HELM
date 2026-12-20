using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests;

public sealed class DiskSensorProviderTests
{
    private const DiskCounterFields AllFields =
        DiskCounterFields.Bytes | DiskCounterFields.Operations | DiskCounterFields.BusyTime;

    private static readonly DiskInfo Sda = new("sda", "Disk 0", "Samsung 990", 2_000_000_000_000, true);
    private static readonly DiskInfo Sda1 = new("sda1", "Partition 1", null, null, false);
    private static readonly DiskInfo Nvme = new("NVMe Disk #1", "Disk 1", null, null, true);

    [Fact]
    public void Declares_totals_and_per_disk_sensors_with_properties()
    {
        var harness = new ProviderHarness(new DiskSensorProvider(new FakeDiskSource(AllFields, Sda, Sda1)));

        Assert.Equal([
            "storage/read", "storage/write",
            "storage/sda/read", "storage/sda/write", "storage/sda/read-ops", "storage/sda/write-ops",
            "storage/sda/active",
            "storage/sda1/read", "storage/sda1/write", "storage/sda1/read-ops", "storage/sda1/write-ops",
            "storage/sda1/active",
        ], harness.Ids);
        Assert.Equal(SensorRole.DiskTotalReadRate, harness.Info("storage/read").Role);
        Assert.Equal(SensorRole.DiskTotalWriteRate, harness.Info("storage/write").Role);
        Assert.Equal(SensorRole.DiskReadRate, harness.Info("storage/sda/read").Role);
        Assert.Equal(SensorRole.DiskWriteRate, harness.Info("storage/sda/write").Role);
        Assert.Equal(SensorRole.DiskActiveTime, harness.Info("storage/sda/active").Role);
        Assert.Equal(SensorKind.DataRate, harness.Info("storage/sda/read").Kind);
        Assert.Equal(SensorKind.Rate, harness.Info("storage/sda/read-ops").Kind);
        Assert.Equal(SensorKind.Utilization, harness.Info("storage/sda/active").Kind);

        var storage = harness.Component("storage");
        Assert.Equal(ComponentKind.Storage, storage.Kind);
        Assert.Equal(ComponentIds.System, storage.Parent);
        var sda = harness.Component("storage/sda");
        Assert.Equal(ComponentKind.Disk, sda.Kind);
        Assert.Equal("Disk 0", sda.Name);
        Assert.Equal(ComponentIds.Storage, sda.Parent);
        Assert.Equal("sda", sda.Properties![ComponentProperties.Key]);
        Assert.Equal("Samsung 990", sda.Properties[ComponentProperties.Model]);
        Assert.Equal("2000000000000", sda.Properties[ComponentProperties.CapacityBytes]);
        Assert.Equal("capacity-bytes", ComponentProperties.CapacityBytes);
        Assert.False(sda.Properties.ContainsKey("capacity"));
        var partition = harness.Component("storage/sda1");
        Assert.False(partition.Properties!.ContainsKey(ComponentProperties.Model));
        Assert.False(partition.Properties.ContainsKey(ComponentProperties.CapacityBytes));
    }

    [Fact]
    public void Disk_capacity_reads_back_through_the_typed_component_helper()
    {
        var time = new FakeTimeProvider();
        using var sampler = new SensorSampler([new DiskSensorProvider(new FakeDiskSource(AllFields, Sda))], null,
            time);

        sampler.Initialize();

        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId("storage/sda"), out var disk));
        Assert.True(disk.TryGetUInt64(ComponentProperties.CapacityBytes, out var capacity));
        Assert.Equal(2_000_000_000_000UL, capacity);
    }

    [Fact]
    public void Colliding_sanitized_disk_keys_get_suffixed_ids_instead_of_faulting_the_provider()
    {
        var time = new FakeTimeProvider();
        var source = new FakeDiskSource(DiskCounterFields.Bytes,
            new DiskInfo("Disk 0", "First", null, null, true),
            new DiskInfo("disk_0", "Second", null, null, true));
        using var sampler = new SensorSampler([new DiskSensorProvider(source)], null, time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        source.Counters[0].ReadBytes += 1_000;
        source.Counters[1].ReadBytes += 3_000;
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
        Assert.Equal(1_000, sink.Last.Get("storage/disk_0/read"));
        Assert.Equal(3_000, sink.Last.Get("storage/disk_0-2/read"));
        Assert.Equal(4_000, sink.Last.Get("storage/read"));
        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId("storage/disk_0-2"), out var second));
        Assert.Equal("disk_0", second.GetProperty(ComponentProperties.Key));
    }

    [Fact]
    public void Disk_keys_are_sanitized_into_component_ids()
    {
        var harness = new ProviderHarness(new DiskSensorProvider(new FakeDiskSource(DiskCounterFields.Bytes, Nvme)));

        Assert.True(harness.Has("storage/nvme_disk__1/read"));
        Assert.Equal("NVMe Disk #1", harness.Component("storage/nvme_disk__1").Properties!["key"]);
    }

    [Fact]
    public void Rates_and_busy_percent_come_from_counters_over_elapsed_time()
    {
        var source = new FakeDiskSource(AllFields, Sda, Sda1);
        var harness = new ProviderHarness(new DiskSensorProvider(source));
        source.Counters[0] = new DiskCounters
        {
            ReadBytes = 10_000, WriteBytes = 20_000, ReadOperations = 5, WriteOperations = 6, BusyTicks = 1_000,
        };
        source.Counters[1] = new DiskCounters { ReadBytes = 1_000 };
        harness.Prime();

        Assert.True(double.IsNaN(harness["storage/read"]));
        Assert.True(double.IsNaN(harness["storage/write"]));
        Assert.True(double.IsNaN(harness["storage/sda/read"]));
        Assert.True(double.IsNaN(harness["storage/sda/active"]));

        source.Counters[0].ReadBytes += 2_000_000;
        source.Counters[0].WriteBytes += 1_000_000;
        source.Counters[0].ReadOperations += 200;
        source.Counters[0].WriteOperations += 100;
        source.Counters[0].BusyTicks += 10_000_000; // 1 s busy in 2 s
        source.Counters[1].ReadBytes += 500_000;
        harness.SampleSeconds(2);

        Assert.Equal(1_000_000, harness["storage/sda/read"]);
        Assert.Equal(500_000, harness["storage/sda/write"]);
        Assert.Equal(100, harness["storage/sda/read-ops"]);
        Assert.Equal(50, harness["storage/sda/write-ops"]);
        Assert.Equal(50, harness["storage/sda/active"], 9);
        Assert.Equal(250_000, harness["storage/sda1/read"]);
        Assert.Equal(0, harness["storage/sda1/write"]);
        Assert.Equal(0, harness["storage/sda1/active"]);

        // The partition's bytes are already counted on its disk.
        Assert.Equal(1_000_000, harness["storage/read"]);
        Assert.Equal(500_000, harness["storage/write"]);
    }

    [Fact]
    public void Busy_time_is_clamped_to_one_hundred_percent()
    {
        var source = new FakeDiskSource(AllFields, Sda);
        var harness = new ProviderHarness(new DiskSensorProvider(source));
        harness.Prime();

        source.Counters[0].BusyTicks += 30_000_000;
        harness.SampleSeconds(2);

        Assert.Equal(100, harness["storage/sda/active"]);
    }

    [Fact]
    public void Totals_are_unavailable_when_no_counting_device_has_a_rate()
    {
        var source = new FakeDiskSource(AllFields, Sda1);
        var harness = new ProviderHarness(new DiskSensorProvider(source));
        harness.Prime();
        source.Counters[0].ReadBytes += 1_000;

        harness.SampleSeconds(1);

        Assert.Equal(1_000, harness["storage/sda1/read"]);
        Assert.True(double.IsNaN(harness["storage/read"]));
        Assert.True(double.IsNaN(harness["storage/write"]));
    }

    [Fact]
    public void Counter_reset_makes_that_rate_unavailable_and_excludes_it_from_totals()
    {
        var other = new DiskInfo("sdb", "Disk 2", null, null, true);
        var source = new FakeDiskSource(DiskCounterFields.Bytes, Sda, other);
        var harness = new ProviderHarness(new DiskSensorProvider(source));
        source.Counters[0].ReadBytes = 1_000_000;
        source.Counters[1].ReadBytes = 1_000;
        harness.Prime();

        source.Counters[0].ReadBytes = 10;
        source.Counters[1].ReadBytes += 3_000;
        harness.SampleSeconds(1);

        Assert.True(double.IsNaN(harness["storage/sda/read"]));
        Assert.Equal(3_000, harness["storage/sdb/read"]);
        Assert.Equal(3_000, harness["storage/read"]);
    }

    [Fact]
    public void Only_supported_counter_fields_get_sensors()
    {
        var bytesOnly = new ProviderHarness(new DiskSensorProvider(new FakeDiskSource(DiskCounterFields.Bytes, Sda)));
        Assert.Equal(["storage/read", "storage/write", "storage/sda/read", "storage/sda/write"], bytesOnly.Ids);

        var source = new FakeDiskSource(DiskCounterFields.Operations | DiskCounterFields.BusyTime, Sda);
        var noBytes = new ProviderHarness(new DiskSensorProvider(source));
        Assert.Equal(["storage/sda/read-ops", "storage/sda/write-ops", "storage/sda/active"], noBytes.Ids);
        noBytes.Prime();
        source.Counters[0].ReadOperations += 10;
        Assert.Equal(SampleStatus.Ok, noBytes.SampleSeconds(1));
        Assert.Equal(10, noBytes["storage/sda/read-ops"]);
    }

    [Fact]
    public void Failed_read_reports_failed()
    {
        var source = new FakeDiskSource(AllFields, Sda) { Fail = true };
        var harness = new ProviderHarness(new DiskSensorProvider(source));

        Assert.Equal(SampleStatus.Failed, harness.Prime());
    }

    [Fact]
    public void Changed_device_list_reports_topology_changed_without_writing_values()
    {
        var source = new FakeDiskSource(DiskCounterFields.Bytes, Sda) { PendingDisks = [Sda, Nvme] };
        var harness = new ProviderHarness(new DiskSensorProvider(source));

        Assert.Equal(SampleStatus.TopologyChanged, harness.Prime());
        Assert.True(double.IsNaN(harness["storage/sda/read"]));
        Assert.True(double.IsNaN(harness["storage/read"]));
    }

    [Fact]
    public void Topology_changed_sample_does_not_advance_the_rate_state_of_surviving_disks()
    {
        var source = new FakeDiskSource(DiskCounterFields.Bytes, Sda);
        var harness = new ProviderHarness(new DiskSensorProvider(source));
        source.Counters[0].ReadBytes = 1_000;
        harness.Prime();

        // The change call must not consume the counters: the resample in the same tick (same elapsed time, as the
        // sampler passes it) still sees the whole delta since the prime.
        source.Counters[0].ReadBytes += 2_000;
        source.PendingDisks = [Sda, Nvme];
        Assert.Equal(SampleStatus.TopologyChanged, harness.SampleSeconds(1));
        harness.Discover();
        Assert.Equal(SampleStatus.Ok, harness.SampleSeconds(1));

        Assert.Equal(2_000, harness["storage/sda/read"]);
        Assert.Equal(2_000, harness["storage/read"]);
        Assert.True(double.IsNaN(harness["storage/nvme_disk__1/read"]));
    }

    [Fact]
    public void Changed_device_list_is_rediscovered_and_resampled_in_the_same_tick()
    {
        var time = new FakeTimeProvider();
        var source = new FakeDiskSource(DiskCounterFields.Bytes, Sda);
        var provider = new DiskSensorProvider(source);
        using var sampler = new SensorSampler([provider], null, time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        source.Counters[0].ReadBytes += 2_000;
        source.PendingDisks = [Sda, Nvme];
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        // The change tick already publishes the new layout; the disk that stayed keeps its rate and the total.
        Assert.Equal(2, sink.Count);
        Assert.Equal(2, sampler.Catalog.Version);
        Assert.Same(sampler.Catalog, sink.Last.Catalog);
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId("storage/nvme_disk__1/read"), out _));
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
        Assert.Equal(2_000, sink.Last.Get("storage/sda/read"));
        Assert.Equal(2_000, sink.Last.Get("storage/read"));
        // The new disk has no previous counter yet: no invented rate.
        Assert.True(double.IsNaN(sink.Last.Get("storage/nvme_disk__1/read")));

        source.Counters[0].ReadBytes += 1_000;
        source.Counters[1].ReadBytes += 4_096;
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        Assert.Equal(1_000, sink.Last.Get("storage/sda/read"));
        Assert.Equal(4_096, sink.Last.Get("storage/nvme_disk__1/read"));
        Assert.Equal(5_096, sink.Last.Get("storage/read"));

        source.Counters[1].ReadBytes += 1_024;
        source.PendingDisks = [Nvme];
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        Assert.Equal(3, sampler.Catalog.Version);
        Assert.False(sampler.Catalog.TryGetSensor(new SensorId("storage/sda/read"), out _));
        Assert.False(sampler.Catalog.TryGetComponent(new ComponentId("storage/sda"), out _));
        Assert.Equal(1_024, sink.Last.Get("storage/nvme_disk__1/read"));
        Assert.Equal(1_024, sink.Last.Get("storage/read"));
    }

    [Fact]
    public void Hotplug_keeps_rates_of_surviving_disks_and_totals_on_every_tick()
    {
        var time = new FakeTimeProvider();
        var sdb = new DiskInfo("sdb", "Disk 2", null, null, true);
        var source = new FakeDiskSource(AllFields, Sda, sdb);
        using var sampler = new SensorSampler([new DiskSensorProvider(source)], null, time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        for (var tick = 0; tick < 6; tick++)
        {
            if (tick == 3)
            {
                // A USB disk appears between sda and sdb at tick 3; counters are bumped before the change is seen.
                source.PendingDisks = [Sda, Nvme, sdb];
            }

            for (var i = 0; i < source.Counters.Length; i++)
            {
                source.Counters[i].ReadBytes += 2_000_000;
                source.Counters[i].BusyTicks += 5_000_000;
            }

            time.SetSeconds(tick);
            sampler.SampleOnce();
        }

        var frames = sink.Frames;
        Assert.Equal(6, frames.Count);
        for (var tick = 1; tick < frames.Count; tick++)
        {
            Assert.Equal(2_000_000, frames[tick].Get("storage/sda/read"));
            Assert.Equal(2_000_000, frames[tick].Get("storage/sdb/read"));
            Assert.Equal(50, frames[tick].Get("storage/sda/active"), 9);
            Assert.Equal(50, frames[tick].Get("storage/sdb/active"), 9);
            var expectedTotal = tick >= 4 ? 6_000_000 : 4_000_000;
            Assert.Equal(expectedTotal, frames[tick].Get("storage/read"));
        }

        Assert.Equal(1, frames[2].Catalog.Version);
        Assert.Equal(2, frames[3].Catalog.Version);
        Assert.True(double.IsNaN(frames[3].Get("storage/nvme_disk__1/read")));
        Assert.Equal(2_000_000, frames[4].Get("storage/nvme_disk__1/read"));
    }

    [Fact]
    public void Failed_read_in_the_sampler_marks_the_provider_failing()
    {
        var time = new FakeTimeProvider();
        var source = new FakeDiskSource(DiskCounterFields.Bytes, Sda) { Fail = true };
        using var sampler = new SensorSampler([new DiskSensorProvider(source)], null, time);

        sampler.SampleOnce();

        Assert.Equal(ProviderState.Failing, sampler.GetProviderStatuses()[0].State);
    }
}

public sealed class NetworkSensorProviderTests
{
    private const NetworkCounterFields AllFields = NetworkCounterFields.Bytes | NetworkCounterFields.Packets;

    private static readonly NetworkInterfaceInfo Eth1 =
        new("eth1", "Ethernet 2", null, NetworkInterfaceKind.Ethernet, null, true);

    private static readonly NetworkInterfaceInfo Eth0 =
        new("eth0", "Ethernet", "Intel I226-V", NetworkInterfaceKind.Ethernet, 2_500_000_000, true);

    private static readonly NetworkInterfaceInfo Loopback =
        new("lo", "Loopback", null, NetworkInterfaceKind.Loopback, null, false);

    private static readonly NetworkInterfaceInfo Wifi =
        new("{4F2A-BEEF}", "Wi-Fi", null, NetworkInterfaceKind.Wireless, null, true);

    [Fact]
    public void Declares_totals_and_per_interface_sensors_with_properties()
    {
        var harness = new ProviderHarness(new NetworkSensorProvider(new FakeNetworkSource(AllFields, Eth0, Loopback)));

        // eth0 knows its link speed from discovery, so it gets a link-speed sensor; lo does not.
        Assert.Equal([
            "net/receive", "net/send",
            "net/eth0/receive", "net/eth0/send", "net/eth0/receive-packets", "net/eth0/send-packets",
            "net/eth0/link-speed",
            "net/lo/receive", "net/lo/send", "net/lo/receive-packets", "net/lo/send-packets",
        ], harness.Ids);
        Assert.Equal(SensorKind.DataRate, harness.Info("net/eth0/link-speed").Kind);
        Assert.Equal(SensorRole.None, harness.Info("net/eth0/link-speed").Role);
        Assert.Equal(SensorRole.NetworkTotalReceiveRate, harness.Info("net/receive").Role);
        Assert.Equal(SensorRole.NetworkTotalSendRate, harness.Info("net/send").Role);
        Assert.Equal(SensorRole.NetworkReceiveRate, harness.Info("net/eth0/receive").Role);
        Assert.Equal(SensorRole.NetworkSendRate, harness.Info("net/eth0/send").Role);
        Assert.Equal(SensorKind.Rate, harness.Info("net/eth0/send-packets").Kind);

        var network = harness.Component("net");
        Assert.Equal(ComponentKind.Network, network.Kind);
        Assert.Equal(ComponentIds.System, network.Parent);
        var eth0 = harness.Component("net/eth0");
        Assert.Equal(ComponentKind.NetworkInterface, eth0.Kind);
        Assert.Equal("Ethernet", eth0.Name);
        Assert.Equal(ComponentIds.Network, eth0.Parent);
        Assert.Equal("eth0", eth0.Properties![ComponentProperties.Key]);
        Assert.Equal("Ethernet", eth0.Properties[ComponentProperties.InterfaceKind]);
        Assert.Equal("Intel I226-V", eth0.Properties[ComponentProperties.Description]);
        // Link speed is a sensor now, not a stringly-typed property; the ad-hoc "kind" key is gone.
        Assert.False(eth0.Properties.ContainsKey("link-speed"));
        Assert.False(eth0.Properties.ContainsKey("kind"));
        var lo = harness.Component("net/lo");
        Assert.Equal("Loopback", lo.Properties![ComponentProperties.InterfaceKind]);
        Assert.False(lo.Properties.ContainsKey(ComponentProperties.Description));
    }

    [Fact]
    public void Static_link_speed_from_discovery_is_reported_in_bytes_per_second()
    {
        var source = new FakeNetworkSource(NetworkCounterFields.Bytes, Eth0, Loopback);
        var harness = new ProviderHarness(new NetworkSensorProvider(source));

        harness.Prime();

        Assert.Equal(2_500_000_000 / 8.0, harness["net/eth0/link-speed"]);
        Assert.False(harness.Has("net/lo/link-speed"));
    }

    [Fact]
    public void Link_speed_field_is_read_on_every_sample_and_zero_means_unavailable()
    {
        var source = new FakeNetworkSource(NetworkCounterFields.Bytes | NetworkCounterFields.LinkSpeed, Eth0, Wifi);
        var harness = new ProviderHarness(new NetworkSensorProvider(source));
        Assert.True(harness.Has("net/eth0/link-speed"));
        Assert.True(harness.Has("net/_4f2a-beef_/link-speed"));

        source.Counters[0].LinkSpeedBitsPerSecond = 1_000_000_000;
        source.Counters[1].LinkSpeedBitsPerSecond = 866_000_000;
        harness.Prime();
        Assert.Equal(125_000_000, harness["net/eth0/link-speed"]);
        Assert.Equal(108_250_000, harness["net/_4f2a-beef_/link-speed"]);

        // The live value wins over the discovery value; a link that went down is unavailable, not 0 and not stale.
        source.Counters[0].LinkSpeedBitsPerSecond = 0;
        source.Counters[1].LinkSpeedBitsPerSecond = 144_000_000;
        harness.SampleSeconds(1);
        Assert.True(double.IsNaN(harness["net/eth0/link-speed"]));
        Assert.Equal(18_000_000, harness["net/_4f2a-beef_/link-speed"]);
    }

    [Fact]
    public void Colliding_sanitized_interface_keys_all_get_sensors_with_a_suffix()
    {
        var time = new FakeTimeProvider();
        var source = new FakeNetworkSource(NetworkCounterFields.Bytes,
            new NetworkInterfaceInfo("Eth 0", "First", null, NetworkInterfaceKind.Ethernet, null, true),
            new NetworkInterfaceInfo("eth_0", "Second", null, NetworkInterfaceKind.Ethernet, null, true),
            new NetworkInterfaceInfo("wlan0", "Wi-Fi", null, NetworkInterfaceKind.Wireless, null, true));
        using var sampler = new SensorSampler([new NetworkSensorProvider(source)], null, time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        source.Counters[0].ReceivedBytes += 100;
        source.Counters[1].ReceivedBytes += 200;
        source.Counters[2].ReceivedBytes += 400;
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Active, status.State);
        Assert.Null(status.LastError);
        Assert.Equal(100, sink.Last.Get("net/eth_0/receive"));
        Assert.Equal(200, sink.Last.Get("net/eth_0-2/receive"));
        Assert.Equal(400, sink.Last.Get("net/wlan0/receive"));
        Assert.Equal(700, sink.Last.Get("net/receive"));
        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId("net/eth_0"), out var first));
        Assert.Equal("Eth 0", first.GetProperty(ComponentProperties.Key));
        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId("net/eth_0-2"), out var second));
        Assert.Equal("eth_0", second.GetProperty(ComponentProperties.Key));
    }

    [Fact]
    public void Interface_keys_are_sanitized_into_component_ids()
    {
        var harness = new ProviderHarness(new NetworkSensorProvider(
            new FakeNetworkSource(NetworkCounterFields.Bytes, Wifi)));

        Assert.True(harness.Has("net/_4f2a-beef_/receive"));
    }

    [Fact]
    public void Rates_come_from_counters_and_totals_exclude_non_counting_interfaces()
    {
        var source = new FakeNetworkSource(AllFields, Eth0, Loopback, Wifi);
        var harness = new ProviderHarness(new NetworkSensorProvider(source));
        source.Counters[0] = new NetworkCounters { ReceivedBytes = 1_000, SentBytes = 1_000 };
        harness.Prime();
        Assert.True(double.IsNaN(harness["net/receive"]));
        Assert.True(double.IsNaN(harness["net/eth0/receive"]));

        source.Counters[0].ReceivedBytes += 1_000_000;
        source.Counters[0].SentBytes += 250_000;
        source.Counters[0].ReceivedPackets += 800;
        source.Counters[0].SentPackets += 200;
        source.Counters[1].ReceivedBytes += 9_000_000;
        source.Counters[1].SentBytes += 9_000_000;
        source.Counters[2].ReceivedBytes += 500_000;
        harness.SampleSeconds(0.5);

        Assert.Equal(2_000_000, harness["net/eth0/receive"]);
        Assert.Equal(500_000, harness["net/eth0/send"]);
        Assert.Equal(1_600, harness["net/eth0/receive-packets"]);
        Assert.Equal(400, harness["net/eth0/send-packets"]);
        Assert.Equal(18_000_000, harness["net/lo/receive"]);
        Assert.Equal(1_000_000, harness["net/_4f2a-beef_/receive"]);
        Assert.Equal(0, harness["net/_4f2a-beef_/send"]);
        Assert.Equal(3_000_000, harness["net/receive"]);
        Assert.Equal(500_000, harness["net/send"]);
    }

    [Fact]
    public void Totals_are_unavailable_when_no_counting_interface_has_a_rate()
    {
        var source = new FakeNetworkSource(NetworkCounterFields.Bytes, Loopback);
        var harness = new ProviderHarness(new NetworkSensorProvider(source));
        harness.Prime();
        source.Counters[0].ReceivedBytes += 100;

        harness.SampleSeconds(1);

        Assert.Equal(100, harness["net/lo/receive"]);
        Assert.True(double.IsNaN(harness["net/receive"]));
        Assert.True(double.IsNaN(harness["net/send"]));
    }

    [Fact]
    public void Only_supported_counter_fields_get_sensors()
    {
        // Eth1 has no link speed from discovery and the source has no LinkSpeed field: no link-speed sensor.
        var bytesOnly = new ProviderHarness(new NetworkSensorProvider(
            new FakeNetworkSource(NetworkCounterFields.Bytes, Eth1)));
        Assert.Equal(["net/receive", "net/send", "net/eth1/receive", "net/eth1/send"], bytesOnly.Ids);

        var withStaticSpeed = new ProviderHarness(new NetworkSensorProvider(
            new FakeNetworkSource(NetworkCounterFields.Bytes, Eth0)));
        Assert.Equal(["net/receive", "net/send", "net/eth0/receive", "net/eth0/send", "net/eth0/link-speed"],
            withStaticSpeed.Ids);

        var source = new FakeNetworkSource(NetworkCounterFields.Packets, Eth1);
        var packetsOnly = new ProviderHarness(new NetworkSensorProvider(source));
        Assert.Equal(["net/eth1/receive-packets", "net/eth1/send-packets"], packetsOnly.Ids);
        packetsOnly.Prime();
        source.Counters[0].SentPackets += 7;
        Assert.Equal(SampleStatus.Ok, packetsOnly.SampleSeconds(1));
        Assert.Equal(7, packetsOnly["net/eth1/send-packets"]);
    }

    [Fact]
    public void Failed_read_reports_failed()
    {
        var source = new FakeNetworkSource(AllFields, Eth0) { Fail = true };
        var harness = new ProviderHarness(new NetworkSensorProvider(source));

        Assert.Equal(SampleStatus.Failed, harness.Prime());
    }

    [Fact]
    public void Changed_interface_list_reports_topology_changed()
    {
        var source = new FakeNetworkSource(NetworkCounterFields.Bytes, Eth0) { PendingInterfaces = [Wifi] };
        var harness = new ProviderHarness(new NetworkSensorProvider(source));

        Assert.Equal(SampleStatus.TopologyChanged, harness.Prime());
        Assert.True(double.IsNaN(harness["net/eth0/receive"]));
    }

    [Fact]
    public void Changed_interface_list_is_rediscovered_and_resampled_in_the_same_tick()
    {
        var time = new FakeTimeProvider();
        var source = new FakeNetworkSource(NetworkCounterFields.Bytes, Eth1);
        using var sampler = new SensorSampler([new NetworkSensorProvider(source)], null, time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        source.Counters[0].ReceivedBytes += 3_000;
        source.PendingInterfaces = [Eth1, Wifi];
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        Assert.Equal(2, sampler.Catalog.Version);
        Assert.Same(sampler.Catalog, sink.Last.Catalog);
        Assert.True(sampler.Catalog.TryGetSensor(new SensorId("net/_4f2a-beef_/send"), out _));
        Assert.Equal(2, sampler.Catalog.GetChildren(ComponentIds.Network).Count);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
        Assert.Equal(3_000, sink.Last.Get("net/eth1/receive"));
        Assert.Equal(3_000, sink.Last.Get("net/receive"));
        Assert.True(double.IsNaN(sink.Last.Get("net/_4f2a-beef_/send")));

        source.Counters[1].SentBytes += 1_000;
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        Assert.Equal(1_000, sink.Last.Get("net/_4f2a-beef_/send"));
        Assert.Equal(1_000, sink.Last.Get("net/send"));
        Assert.Equal(0, sink.Last.Get("net/eth1/receive"));
    }

    [Fact]
    public void Container_interface_churn_never_blanks_surviving_interfaces_or_totals()
    {
        var time = new FakeTimeProvider();
        var veth = new NetworkInterfaceInfo("veth1a2b", "veth1a2b", null, NetworkInterfaceKind.Virtual, null, false);
        var source = new FakeNetworkSource(AllFields, Eth1, Wifi);
        using var sampler = new SensorSampler([new NetworkSensorProvider(source)], null, time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        for (var tick = 0; tick < 7; tick++)
        {
            // A container starts at tick 2 and stops at tick 4.
            source.PendingInterfaces = tick switch
            {
                2 => [Eth1, veth, Wifi],
                4 => [Eth1, Wifi],
                _ => null,
            };
            for (var i = 0; i < source.Counters.Length; i++)
            {
                source.Counters[i].ReceivedBytes += 10_000;
                source.Counters[i].SentPackets += 5;
            }

            time.SetSeconds(tick);
            sampler.SampleOnce();
        }

        var frames = sink.Frames;
        Assert.Equal(7, frames.Count);
        for (var tick = 1; tick < frames.Count; tick++)
        {
            Assert.Equal(10_000, frames[tick].Get("net/eth1/receive"));
            Assert.Equal(10_000, frames[tick].Get("net/_4f2a-beef_/receive"));
            Assert.Equal(5, frames[tick].Get("net/eth1/send-packets"));
            Assert.Equal(20_000, frames[tick].Get("net/receive"));
        }

        Assert.Equal(1, frames[1].Catalog.Version);
        Assert.Equal(2, frames[2].Catalog.Version);
        Assert.True(double.IsNaN(frames[2].Get("net/veth1a2b/receive")));
        Assert.Equal(10_000, frames[3].Get("net/veth1a2b/receive"));
        Assert.Equal(3, frames[4].Catalog.Version);
        Assert.False(frames[4].Has("net/veth1a2b/receive"));
    }
}
