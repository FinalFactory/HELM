using System.Text;
using Helm.Core.Platform;
using Helm.Platform.MacOS.Network;

namespace Helm.Platform.MacOS.Tests;

public sealed class NetworkParsingTests
{
    private const byte IftEther = 0x06;
    private const byte IftLoop = 0x18;
    private const byte IftOther = 0x01;
    private const byte IftBridge = 0xd1;

    [Fact]
    public void Reader_returns_ifinfo2_messages_and_skips_others()
    {
        var buffer = new RouteMessageBuilder()
            .AddInterface("lo0", IftLoop, 1000, 1000, 10, 10, index: 1)
            .AddAddressMessage()
            .AddInterface("en0", IftEther, 123_456_789_012, 98_765, 4_000_000_000_123, 55, index: 6,
                baudrate: 1_000_000_000)
            .AddAddressMessage()
            .ToArray();

        var reader = new RouteMessageReader(buffer);
        Assert.True(reader.TryReadNext(out var loopback));
        Assert.Equal("lo0", Encoding.ASCII.GetString(loopback.Name));
        Assert.Equal(IftLoop, loopback.Type);

        Assert.True(reader.TryReadNext(out var ethernet));
        Assert.Equal("en0", Encoding.ASCII.GetString(ethernet.Name));
        Assert.Equal(1_000_000_000UL, ethernet.Counters.LinkSpeedBitsPerSecond);
        Assert.Equal(123_456_789_012UL, ethernet.Counters.ReceivedBytes);
        Assert.Equal(98_765UL, ethernet.Counters.SentBytes);
        Assert.Equal(4_000_000_000_123UL, ethernet.Counters.ReceivedPackets);
        Assert.Equal(55UL, ethernet.Counters.SentPackets);

        Assert.False(reader.TryReadNext(out _));
    }

    [Fact]
    public void Reader_skips_interfaces_without_a_link_name()
    {
        var buffer = new RouteMessageBuilder()
            .AddInterface("en0", IftEther, 1, 2, 3, 4, addresses: 0)
            .AddInterface("en1", IftEther, 1, 2, 3, 4, family: 2)
            .AddInterface("en2", IftEther, 1, 2, 3, 4)
            .ToArray();

        var reader = new RouteMessageReader(buffer);
        Assert.True(reader.TryReadNext(out var record));
        Assert.Equal("en2", Encoding.ASCII.GetString(record.Name));
        Assert.False(reader.TryReadNext(out _));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 5, 0x12 })] // msglen 0 would loop forever
    [InlineData(new byte[] { 0xFF, 0x00, 5, 0x12, 0, 0 })] // msglen beyond the buffer
    [InlineData(new byte[] { 3, 0 })] // shorter than a message header
    public void Reader_stops_at_malformed_messages(byte[] tail)
    {
        var buffer = new RouteMessageBuilder()
            .AddInterface("en0", IftEther, 1, 2, 3, 4)
            .AddRaw(tail)
            .AddInterface("en1", IftEther, 1, 2, 3, 4)
            .ToArray();

        var reader = new RouteMessageReader(buffer);
        Assert.True(reader.TryReadNext(out _));
        Assert.False(reader.TryReadNext(out _));
    }

    [Fact]
    public void Reader_rejects_a_name_longer_than_the_sockaddr()
    {
        var buffer = new RouteMessageBuilder().AddInterface("en0", IftEther, 1, 2, 3, 4).ToArray();
        buffer[160 + 5] = 200; // sdl_nlen beyond sdl_len

        Assert.False(new RouteMessageReader(buffer).TryReadNext(out _));
    }

    [Fact]
    public void Mib_reader_returns_64_bit_counters_and_skips_detached_entries()
    {
        var buffer = new InterfaceMibBuilder()
            .AddInterface("lo0", IftLoop, 1000, 1000, 10, 10)
            .AddDetached()
            .AddInterface("en0", IftEther, 123_456_789_012, 98_765, 4_000_000_000_123, 55, baudrate: 1_000_000_000)
            .ToArray();

        var reader = new InterfaceMibReader(buffer);
        Assert.True(reader.TryReadNext(out var loopback));
        Assert.Equal("lo0", Encoding.ASCII.GetString(loopback.Name));
        Assert.Equal(IftLoop, loopback.Type);

        Assert.True(reader.TryReadNext(out var ethernet));
        Assert.Equal("en0", Encoding.ASCII.GetString(ethernet.Name));
        Assert.Equal(IftEther, ethernet.Type);
        Assert.Equal(1_000_000_000UL, ethernet.Counters.LinkSpeedBitsPerSecond);
        Assert.Equal(123_456_789_012UL, ethernet.Counters.ReceivedBytes);
        Assert.Equal(98_765UL, ethernet.Counters.SentBytes);
        Assert.Equal(4_000_000_000_123UL, ethernet.Counters.ReceivedPackets);
        Assert.Equal(55UL, ethernet.Counters.SentPackets);

        Assert.False(reader.TryReadNext(out _));
    }

    [Fact]
    public void Mib_reader_takes_a_name_that_fills_ifnamsiz()
    {
        var buffer = new InterfaceMibBuilder().AddInterface("abcdefghijklmnop", IftOther, 1, 2, 3, 4).ToArray();

        Assert.True(new InterfaceMibReader(buffer).TryReadNext(out var record));
        Assert.Equal("abcdefghijklmnop", Encoding.ASCII.GetString(record.Name));
    }

    [Fact]
    public void Mib_reader_ignores_a_trailing_partial_entry()
    {
        var buffer = new InterfaceMibBuilder()
            .AddInterface("en0", IftEther, 1, 2, 3, 4)
            .AddRaw((byte)'e', (byte)'n', (byte)'1', 0)
            .ToArray();

        var reader = new InterfaceMibReader(buffer);
        Assert.True(reader.TryReadNext(out _));
        Assert.False(reader.TryReadNext(out _));
    }

    [Theory]
    [InlineData(0UL, 0UL)]
    [InlineData(100_000_000UL, 100_000_000UL)]
    [InlineData(4_294_967_294UL, 4_294_967_294UL)]
    [InlineData(4_294_967_295UL, 0UL)] // xnu pins if_baudrate to 32 bits: "4.29 Gbit/s or more"
    public void Link_speed_treats_the_32_bit_ceiling_as_unknown(ulong baudrate, ulong expected) =>
        Assert.Equal(expected, InterfaceLinkSpeed.FromBaudrate(baudrate));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Table_builds_interfaces_and_writes_counters_in_order(bool mib)
    {
        var table = new InterfaceTable(Format(mib), () => new Dictionary<string, InterfaceDescription>
        {
            ["en0"] = new("Wi-Fi", IsWireless: true),
            ["en1"] = new("Thunderbolt Ethernet", IsWireless: false),
        });
        table.Rebuild(Sample(mib, 10));

        Assert.Collection(table.Interfaces,
            lo =>
            {
                Assert.Equal("lo0", lo.Key);
                Assert.Equal(NetworkInterfaceKind.Loopback, lo.Kind);
                Assert.False(lo.CountsTowardTotal);
            },
            wifi =>
            {
                Assert.Equal("en0", wifi.Key);
                Assert.Equal("Wi-Fi (en0)", wifi.Name);
                Assert.Equal(NetworkInterfaceKind.Wireless, wifi.Kind);
                Assert.Equal(866_000_000UL, wifi.LinkSpeedBitsPerSecond);
                Assert.True(wifi.CountsTowardTotal);
            },
            wired =>
            {
                Assert.Equal(NetworkInterfaceKind.Ethernet, wired.Kind);
                Assert.Null(wired.LinkSpeedBitsPerSecond); // 10 GbE saturates the 32-bit if_baudrate
                Assert.True(wired.CountsTowardTotal);
            },
            tunnel =>
            {
                Assert.Equal("utun0", tunnel.Name);
                Assert.Equal(NetworkInterfaceKind.Tunnel, tunnel.Kind);
                Assert.Null(tunnel.LinkSpeedBitsPerSecond);
                Assert.False(tunnel.CountsTowardTotal);
            },
            bridge => Assert.Equal(NetworkInterfaceKind.Virtual, bridge.Kind));

        var counters = new NetworkCounters[table.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, table.Update(Sample(mib, 20), counters));
        Assert.Equal(20UL * 1000 + 1, counters[1].ReceivedBytes);
        Assert.Equal(20UL * 2000 + 1, counters[1].SentBytes);
        Assert.Equal(20UL * 1000 + 2, counters[2].ReceivedBytes);
        Assert.Equal(20UL * 1000 + 4, counters[4].ReceivedBytes);
        Assert.Equal(866_000_000UL, counters[1].LinkSpeedBitsPerSecond);
        Assert.Equal(0UL, counters[2].LinkSpeedBitsPerSecond);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Table_matches_by_name_when_the_order_changes(bool mib)
    {
        var table = new InterfaceTable(Format(mib));
        table.Rebuild(Builder(mib)
            .Add("en0", IftEther, 1, 1, 1, 1)
            .Add("en1", IftEther, 2, 2, 2, 2)
            .ToArray());

        var counters = new NetworkCounters[2];
        var status = table.Update(Builder(mib)
            .Add("en1", IftEther, 20, 20, 20, 20)
            .Add("en0", IftEther, 10, 10, 10, 10)
            .ToArray(), counters);

        Assert.Equal(DeviceReadStatus.Ok, status);
        Assert.Equal(10UL, counters[0].ReceivedBytes);
        Assert.Equal(20UL, counters[1].ReceivedBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Table_reports_changed_when_an_interface_appears_or_disappears(bool mib)
    {
        var table = new InterfaceTable(Format(mib));
        table.Rebuild(Builder(mib).Add("en0", IftEther, 1, 1, 1, 1).ToArray());
        var before = table.Interfaces;

        var counters = new NetworkCounters[1];
        var added = Builder(mib)
            .Add("en0", IftEther, 1, 1, 1, 1)
            .Add("utun3", IftOther, 1, 1, 1, 1)
            .ToArray();
        Assert.Equal(DeviceReadStatus.Changed, table.Update(added, counters));
        Assert.NotSame(before, table.Interfaces);
        Assert.Equal(["en0", "utun3"], table.Interfaces.Select(i => i.Key));

        counters = new NetworkCounters[2];
        Assert.Equal(DeviceReadStatus.Ok, table.Update(added, counters));

        var removed = Builder(mib).Add("utun3", IftOther, 1, 1, 1, 1).ToArray();
        Assert.Equal(DeviceReadStatus.Changed, table.Update(removed, counters));
        Assert.Equal(["utun3"], table.Interfaces.Select(i => i.Key));
    }

    [Fact]
    public void Route_message_byte_counters_wrap_at_32_bits()
    {
        // Since macOS 13, NET_RT_IFLIST2 truncates ifi_ibytes/ifi_obytes to 32 bits (and rounds them to 1 KiB) for
        // processes that are not platform binaries (xnu bsd/net/rtsock.c ALIGN_BYTES).
        var table = new InterfaceTable(InterfaceListFormat.RouteMessages);
        table.Rebuild(new RouteMessageBuilder().AddInterface("en0", IftEther, 0xFFFFFC00, 0x400, 1, 1).ToArray());
        var counters = new NetworkCounters[1];

        Assert.Equal(DeviceReadStatus.Ok, table.Update(
            new RouteMessageBuilder().AddInterface("en0", IftEther, 0xFFFFFC00, 0x400, 1, 1).ToArray(), counters));
        var first = counters[0];
        Assert.Equal(DeviceReadStatus.Ok, table.Update(
            new RouteMessageBuilder().AddInterface("en0", IftEther, 0x400, 0xC00, 2, 2).ToArray(), counters));

        Assert.Equal(2048UL, counters[0].ReceivedBytes - first.ReceivedBytes);
        Assert.Equal(2048UL, counters[0].SentBytes - first.SentBytes);
        Assert.Equal(1UL, counters[0].ReceivedPackets - first.ReceivedPackets);
    }

    [Fact]
    public void Route_message_wrap_state_survives_a_rebuild()
    {
        var table = new InterfaceTable(InterfaceListFormat.RouteMessages);
        table.Rebuild(new RouteMessageBuilder().AddInterface("en0", IftEther, 0xFFFFF000, 0, 1, 1).ToArray());
        var counters = new NetworkCounters[1];
        table.Update(new RouteMessageBuilder().AddInterface("en0", IftEther, 0xFFFFF000, 0, 1, 1).ToArray(), counters);
        table.Update(new RouteMessageBuilder().AddInterface("en0", IftEther, 0x1000, 0, 1, 1).ToArray(), counters);
        var wrapped = counters[0].ReceivedBytes;
        Assert.Equal(0x1_0000_1000UL, wrapped);

        // utun0 appears in front: en0 moves to index 1 but keeps its widened counter.
        var added = new RouteMessageBuilder()
            .AddInterface("utun0", IftOther, 5, 5, 1, 1)
            .AddInterface("en0", IftEther, 0x2000, 0, 1, 1)
            .ToArray();
        Assert.Equal(DeviceReadStatus.Changed, table.Update(added, counters));
        counters = new NetworkCounters[2];
        Assert.Equal(DeviceReadStatus.Ok, table.Update(added, counters));

        Assert.Equal(wrapped + 0x1000, counters[1].ReceivedBytes);
        Assert.Equal(5UL, counters[0].ReceivedBytes);
    }

    [Fact]
    public void Mib_byte_counters_stay_64_bit()
    {
        var table = new InterfaceTable(InterfaceListFormat.InterfaceMib);
        var buffer = new InterfaceMibBuilder().AddInterface("en0", IftEther, 0x1_0000_0400, 5_000_000_000, 1, 1)
            .ToArray();
        table.Rebuild(buffer);
        var counters = new NetworkCounters[1];

        Assert.Equal(DeviceReadStatus.Ok, table.Update(buffer, counters));
        Assert.Equal(0x1_0000_0400UL, counters[0].ReceivedBytes);
        Assert.Equal(5_000_000_000UL, counters[0].SentBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Table_update_allocates_nothing_in_steady_state(bool mib)
    {
        var table = new InterfaceTable(Format(mib));
        var buffer = Sample(mib, 1);
        table.Rebuild(buffer);
        var counters = new NetworkCounters[table.Interfaces.Count];

        // Warm up (JIT, static initializers).
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(DeviceReadStatus.Ok, table.Update(buffer, counters));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            table.Update(buffer, counters);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [InlineData("en0", IftEther, false, NetworkInterfaceKind.Ethernet)]
    [InlineData("en0", IftEther, true, NetworkInterfaceKind.Wireless)]
    [InlineData("lo0", IftLoop, false, NetworkInterfaceKind.Loopback)]
    [InlineData("utun4", IftOther, false, NetworkInterfaceKind.Tunnel)]
    [InlineData("ipsec0", IftOther, false, NetworkInterfaceKind.Tunnel)]
    [InlineData("gif0", 0x37, false, NetworkInterfaceKind.Tunnel)]
    [InlineData("stf0", 0x39, false, NetworkInterfaceKind.Tunnel)]
    [InlineData("bridge0", IftBridge, false, NetworkInterfaceKind.Virtual)]
    [InlineData("awdl0", IftEther, false, NetworkInterfaceKind.Virtual)]
    [InlineData("llw0", IftEther, false, NetworkInterfaceKind.Virtual)]
    [InlineData("anpi1", IftEther, false, NetworkInterfaceKind.Virtual)]
    [InlineData("ap1", IftEther, true, NetworkInterfaceKind.Virtual)]
    [InlineData("vmenet0", IftEther, false, NetworkInterfaceKind.Virtual)]
    [InlineData("pdp_ip0", 0xff, false, NetworkInterfaceKind.Cellular)]
    [InlineData("apple0", IftEther, false, NetworkInterfaceKind.Ethernet)] // "ap" needs a unit number
    [InlineData("xyz0", IftOther, false, NetworkInterfaceKind.Other)]
    public void Classifier_maps_names_and_types(string name, byte type, bool wireless, NetworkInterfaceKind expected) =>
        Assert.Equal(expected, InterfaceClassifier.Classify(Encoding.ASCII.GetBytes(name), type, wireless));

    private static InterfaceListFormat Format(bool mib) =>
        mib ? InterfaceListFormat.InterfaceMib : InterfaceListFormat.RouteMessages;

    private static IInterfaceListBuilder Builder(bool mib) =>
        mib ? new InterfaceMibBuilder() : new RouteMessageBuilder();

    /// <summary>
    /// lo0, en0 (Wi-Fi, 866 Mbit/s), en1 (10 GbE, so if_baudrate is pinned at 2^32-1), utun0, bridge0; counters
    /// scale with <paramref name="tick"/>. The route format also gets the address messages the reader must skip.
    /// </summary>
    private static byte[] Sample(bool mib, ulong tick)
    {
        if (mib)
        {
            return Builder(mib)
                .Add("lo0", IftLoop, tick * 1000, tick * 1000, tick, tick)
                .Add("en0", IftEther, tick * 1000 + 1, tick * 2000 + 1, tick, tick, baudrate: 866_000_000)
                .Add("en1", IftEther, tick * 1000 + 2, tick * 2000 + 2, tick, tick, baudrate: uint.MaxValue)
                .Add("utun0", IftOther, tick * 1000 + 3, tick * 2000 + 3, tick, tick)
                .Add("bridge0", IftBridge, tick * 1000 + 4, tick * 2000 + 4, tick, tick)
                .ToArray();
        }

        return new RouteMessageBuilder()
            .AddInterface("lo0", IftLoop, tick * 1000, tick * 1000, tick, tick, index: 1)
            .AddAddressMessage()
            .AddInterface("en0", IftEther, tick * 1000 + 1, tick * 2000 + 1, tick, tick, index: 6,
                baudrate: 866_000_000)
            .AddAddressMessage()
            .AddAddressMessage()
            .AddInterface("en1", IftEther, tick * 1000 + 2, tick * 2000 + 2, tick, tick, index: 7,
                baudrate: uint.MaxValue)
            .AddInterface("utun0", IftOther, tick * 1000 + 3, tick * 2000 + 3, tick, tick, index: 15)
            .AddInterface("bridge0", IftBridge, tick * 1000 + 4, tick * 2000 + 4, tick, tick, index: 16)
            .ToArray();
    }
}
