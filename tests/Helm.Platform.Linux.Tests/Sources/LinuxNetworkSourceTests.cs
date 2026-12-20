using Helm.Core.Platform;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxNetworkSourceTests
{
    [Fact]
    public void Classifies_interfaces_and_counts_only_physical_ones()
    {
        using var source = LinuxNetworkSource.TryCreate(FixtureTree.Captured("server"));

        Assert.NotNull(source);
        var interfaces = source.Interfaces;
        Assert.Equal(["lo", "enp3s0", "wlan0", "docker0", "veth1a2b3c", "wg0"], interfaces.Select(i => i.Key));
        Assert.Equal(
            [
                NetworkInterfaceKind.Loopback, NetworkInterfaceKind.Ethernet, NetworkInterfaceKind.Wireless,
                NetworkInterfaceKind.Virtual, NetworkInterfaceKind.Virtual, NetworkInterfaceKind.Tunnel,
            ],
            interfaces.Select(i => i.Kind));
        Assert.Equal([false, true, true, false, false, false], interfaces.Select(i => i.CountsTowardTotal));
        // Mb/s -> bit/s; -1 (wlan0) and missing files are unknown.
        Assert.Equal([null, 1_000_000_000UL, null, null, 10_000_000_000UL, null],
            interfaces.Select(i => i.LinkSpeedBitsPerSecond));
        Assert.Equal(NetworkCounterFields.Bytes | NetworkCounterFields.Packets | NetworkCounterFields.LinkSpeed,
            source.SupportedFields);
    }

    [Fact]
    public void Counters_are_exact_including_names_glued_to_wide_counters()
    {
        using var source = LinuxNetworkSource.TryCreate(FixtureTree.Captured("server"));
        Assert.NotNull(source);
        var counters = new NetworkCounters[source.Interfaces.Count];

        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));

        // "enp3s0:123456789012 1000000    1    2    0     0          0      5000 987654321  900000 …"
        Assert.Equal(Counters(123456789012, 987654321, 1000000, 900000, linkSpeed: 1_000_000_000), counters[1]);
        Assert.Equal(Counters(1000, 1000, 10, 10), counters[0]);
        Assert.Equal(Counters(70000, 80000, 700, 800), counters[5]);
    }

    [Fact]
    public void Container_without_physical_interfaces_counts_every_non_loopback_interface()
    {
        // Captured in a Docker container: eth0 is a veth without a device link.
        using var source = LinuxNetworkSource.TryCreate(FixtureTree.Captured("wsl"));

        Assert.NotNull(source);
        Assert.Equal(["lo", "eth0"], source.Interfaces.Select(i => i.Key));
        Assert.Equal([NetworkInterfaceKind.Loopback, NetworkInterfaceKind.Virtual],
            source.Interfaces.Select(i => i.Kind));
        Assert.Equal([false, true], source.Interfaces.Select(i => i.CountsTowardTotal));
        Assert.Equal([null, 10_000_000_000UL], source.Interfaces.Select(i => i.LinkSpeedBitsPerSecond));

        var counters = new NetworkCounters[2];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(Counters(302, 42, 3, 1, linkSpeed: 10_000_000_000), counters[1]);
    }

    [Fact]
    public void Added_interface_reports_changed_then_reads_with_the_new_list()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxNetworkSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var before = source.Interfaces;
        Assert.Equal(DeviceReadStatus.Ok, source.Read(new NetworkCounters[6]));
        Assert.Same(before, source.Interfaces);

        tree.Write("sys/class/net/tun0/type", "65534\n");
        File.AppendAllText(tree.PathOf("proc/net/dev"),
            "  tun0:     111       2    0    0    0     0          0         0      222       3    0    0    0     0" +
            "       0          0\n");

        Assert.Equal(DeviceReadStatus.Changed, source.Read(new NetworkCounters[6]));
        Assert.NotSame(before, source.Interfaces);
        Assert.Equal(7, source.Interfaces.Count);
        Assert.Equal(("tun0", NetworkInterfaceKind.Tunnel, false),
            (source.Interfaces[6].Key, source.Interfaces[6].Kind, source.Interfaces[6].CountsTowardTotal));

        var counters = new NetworkCounters[7];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(Counters(111, 222, 2, 3), counters[6]);
    }

    [Fact]
    public void Removed_interface_reports_changed_then_reads_with_the_new_list()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxNetworkSource.TryCreate(tree.Options);
        Assert.NotNull(source);

        LinuxDiskSourceTests.RemoveLines(tree, "proc/net/dev", "veth1a2b3c:");

        Assert.Equal(DeviceReadStatus.Changed, source.Read(new NetworkCounters[6]));
        Assert.Equal(["lo", "enp3s0", "wlan0", "docker0", "wg0"], source.Interfaces.Select(i => i.Key));
        var counters = new NetworkCounters[5];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(Counters(70000, 80000, 700, 800), counters[4]);
    }

    [Fact]
    public void Renamed_interface_is_detected_even_with_the_same_count()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxNetworkSource.TryCreate(tree.Options);
        Assert.NotNull(source);

        LinuxDiskSourceTests.Replace(tree, "proc/net/dev", " wlan0:", " wlan1:");

        Assert.Equal(DeviceReadStatus.Changed, source.Read(new NetworkCounters[6]));
        Assert.Equal("wlan1", source.Interfaces[2].Key);
    }

    [Fact]
    public void Link_speed_is_reported_on_every_read_and_refreshed_at_its_interval()
    {
        using var tree = FixtureTree.CopyOf("server");
        using var source = LinuxNetworkSource.TryCreate(tree.Options);
        Assert.NotNull(source);
        var counters = new NetworkCounters[6];

        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        // enp3s0 1000 Mb/s, veth 10000 Mb/s; lo has no file, wlan0 reports -1: unknown is 0.
        Assert.Equal([0UL, 1_000_000_000UL, 0UL, 0UL, 10_000_000_000UL, 0UL],
            counters.Select(c => c.LinkSpeedBitsPerSecond));

        // Renegotiated to 100 Mb/s: shown once the refresh interval has passed, not on every read.
        tree.Write("sys/class/net/enp3s0/speed", "100\n");
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(1_000_000_000UL, counters[1].LinkSpeedBitsPerSecond);

        source.LinkSpeedRefreshInterval = TimeSpan.Zero;
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(100_000_000UL, counters[1].LinkSpeedBitsPerSecond);

        // Cable pulled: the attribute fails with EINVAL (here: no longer a number).
        tree.Write("sys/class/net/enp3s0/speed", "");
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(0UL, counters[1].LinkSpeedBitsPerSecond);
    }

    [Fact]
    public void Warm_reads_that_refresh_the_link_speed_do_not_allocate()
    {
        using var source = LinuxNetworkSource.TryCreate(FixtureTree.Captured("server"));
        Assert.NotNull(source);
        source.LinkSpeedRefreshInterval = TimeSpan.Zero;
        var counters = new NetworkCounters[source.Interfaces.Count];

        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(0, Allocations.Measure(() => source.Read(counters)));
    }

    [Fact]
    public void Missing_net_dev_yields_no_source()
    {
        using var tree = FixtureTree.Empty();
        Assert.Null(LinuxNetworkSource.TryCreate(tree.Options));
    }

    [Fact]
    public void Warm_reads_do_not_allocate()
    {
        using var source = LinuxNetworkSource.TryCreate(FixtureTree.Captured("server"));
        Assert.NotNull(source);
        var counters = new NetworkCounters[source.Interfaces.Count];

        // Assertions stay outside the measured loop: Assert.Equal on enums allocates.
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        Assert.Equal(0, Allocations.Measure(() => source.Read(counters)));
    }

    private static NetworkCounters Counters(ulong receivedBytes, ulong sentBytes, ulong receivedPackets,
        ulong sentPackets, ulong linkSpeed = 0) => new()
    {
        ReceivedBytes = receivedBytes,
        SentBytes = sentBytes,
        ReceivedPackets = receivedPackets,
        SentPackets = sentPackets,
        LinkSpeedBitsPerSecond = linkSpeed,
    };
}
