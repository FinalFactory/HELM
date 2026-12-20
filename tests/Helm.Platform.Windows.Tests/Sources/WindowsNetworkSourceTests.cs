using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsNetworkSourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Interfaces_match_what_dotnet_reports()
    {
        using var source = WindowsNetworkSource.Create();
        var counters = new NetworkCounters[source.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        var managed = NetworkInterface.GetAllNetworkInterfaces();

        Assert.NotEmpty(source.Interfaces);
        for (var i = 0; i < source.Interfaces.Count; i++)
        {
            var info = source.Interfaces[i];
            output.WriteLine($"{info.Key} | {info.Name} | {info.Description} | {info.Kind} | "
                + $"{info.LinkSpeedBitsPerSecond / 1e6} Mbit/s | total {info.CountsTowardTotal} | "
                + $"rx {counters[i].ReceivedBytes} tx {counters[i].SentBytes} | "
                + $"pkts {counters[i].ReceivedPackets}/{counters[i].SentPackets}");

            Assert.True(Guid.TryParseExact(info.Key, "D", out _));
            Assert.False(string.IsNullOrWhiteSpace(info.Name));
            Assert.NotEqual(NetworkInterfaceKind.Loopback, info.Kind);

            // .NET reads the same MIB_IF_ROW2 for the same interface, so names and counters must agree; this pins
            // the hand-written struct offsets to the real OS layout.
            var match = managed.SingleOrDefault(n => Guid.TryParse(n.Id, out var id) && id == Guid.Parse(info.Key));
            if (match is null)
            {
                continue;
            }

            Assert.Equal(match.Name, info.Name);
            Assert.Equal(match.Description, info.Description);
            var statistics = match.GetIPStatistics();
            Assert.InRange(statistics.BytesReceived, (long)counters[i].ReceivedBytes,
                (long)counters[i].ReceivedBytes + (100L << 20));
            Assert.InRange(statistics.BytesSent, (long)counters[i].SentBytes,
                (long)counters[i].SentBytes + (100L << 20));
        }

        Assert.Contains(source.Interfaces, static i => i.CountsTowardTotal);
    }

    [WindowsFact]
    public void Read_reports_the_current_link_speed()
    {
        // Regression: the speed was read once at discovery and never refreshed (Wi-Fi rates change continuously).
        using var source = WindowsNetworkSource.Create();
        Assert.True((source.SupportedFields & NetworkCounterFields.LinkSpeed) != 0);

        var counters = new NetworkCounters[source.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
        var managed = NetworkInterface.GetAllNetworkInterfaces();
        var compared = 0;
        for (var i = 0; i < counters.Length; i++)
        {
            var key = Guid.Parse(source.Interfaces[i].Key);
            var match = managed.SingleOrDefault(n => Guid.TryParse(n.Id, out var id) && id == key);
            output.WriteLine($"{source.Interfaces[i].Name}: {counters[i].LinkSpeedBitsPerSecond / 1e6} Mbit/s, "
                + $".NET {match?.Speed / 1e6} Mbit/s ({match?.OperationalStatus})");
            if (match is { OperationalStatus: OperationalStatus.Up, Speed: > 0 })
            {
                // .NET reads ReceiveLinkSpeed of the same MIB_IF_ROW2.
                Assert.Equal((ulong)match.Speed, counters[i].LinkSpeedBitsPerSecond);
                compared++;
            }
        }

        Assert.True(compared > 0, "no interface is up");
    }

    [WindowsFact]
    public void Steady_reads_do_not_rescan_the_interface_table()
    {
        // Regression: GetIfTable2 (~0.7 ms) ran every 5 s, which is every tick at the 10 s background cadence.
        // Changes now arrive through NotifyIpInterfaceChange; without one, 6 s of reads scan nothing.
        using var source = WindowsNetworkSource.Create();
        Assert.True(source.HasChangeNotification);
        var counters = new NetworkCounters[source.Interfaces.Count];
        var end = Environment.TickCount64 + 6_000;
        while (Environment.TickCount64 < end)
        {
            Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
            Thread.Sleep(250);
        }

        output.WriteLine($"table scans {source.TableScanCount}, notifications {source.NotificationCount}");
        if (source.NotificationCount == 0)
        {
            Assert.Equal(0, source.TableScanCount);
        }
    }

    [WindowsFact]
    public void A_change_notification_triggers_one_rescan_on_the_next_read()
    {
        // The initial notification goes through the same unmanaged callback as a real interface change.
        using var source = WindowsNetworkSource.Create(initialNotification: true);
        var deadline = Environment.TickCount64 + 5_000;
        while (source.NotificationCount == 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(20);
        }

        output.WriteLine($"notifications {source.NotificationCount}");
        Assert.True(source.NotificationCount > 0, "the callback never ran");

        var counters = new NetworkCounters[source.Interfaces.Count];
        var status = source.Read(counters);
        Assert.Equal(1, source.TableScanCount);
        if (status == DeviceReadStatus.Ok)
        {
            // Handled: the next read does not scan again.
            Assert.Equal(DeviceReadStatus.Ok, source.Read(counters));
            Assert.Equal(1, source.TableScanCount);
        }
    }

    [WindowsFact]
    public void Counters_never_go_backwards()
    {
        using var source = WindowsNetworkSource.Create();
        var first = new NetworkCounters[source.Interfaces.Count];
        var second = new NetworkCounters[source.Interfaces.Count];
        Assert.Equal(DeviceReadStatus.Ok, source.Read(first));
        Thread.Sleep(250);
        Assert.Equal(DeviceReadStatus.Ok, source.Read(second));
        for (var i = 0; i < first.Length; i++)
        {
            Assert.True(second[i].ReceivedBytes >= first[i].ReceivedBytes);
            Assert.True(second[i].SentBytes >= first[i].SentBytes);
            Assert.True(second[i].ReceivedPackets >= first[i].ReceivedPackets);
            Assert.True(second[i].SentPackets >= first[i].SentPackets);
        }
    }

    [WindowsFact]
    public void Warm_Read_allocates_nothing()
    {
        using var source = WindowsNetworkSource.Create();
        var counters = new NetworkCounters[source.Interfaces.Count];
        var allocated = SourceTestHelpers.MeasureAllocations(() => source.Read(counters), 100);
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Read_cost_is_reported()
    {
        using var source = WindowsNetworkSource.Create();
        var counters = new NetworkCounters[source.Interfaces.Count];
        source.Read(counters);
        const int reads = 100;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < reads; i++)
        {
            source.Read(counters);
        }

        var perRead = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds / reads;
        output.WriteLine($"Read ({source.Interfaces.Count} interfaces): {perRead:F3} ms per read");
        Assert.True(perRead < 20);
    }

    [WindowsFact]
    public void Kind_and_link_speed_mapping()
    {
        Assert.Equal(NetworkInterfaceKind.Ethernet, WindowsNetworkSource.ToKind(6, hardware: true));
        Assert.Equal(NetworkInterfaceKind.Virtual, WindowsNetworkSource.ToKind(6, hardware: false));
        Assert.Equal(NetworkInterfaceKind.Wireless, WindowsNetworkSource.ToKind(71, hardware: true));
        Assert.Equal(NetworkInterfaceKind.Loopback, WindowsNetworkSource.ToKind(24, hardware: false));
        Assert.Equal(NetworkInterfaceKind.Tunnel, WindowsNetworkSource.ToKind(131, hardware: false));
        Assert.Equal(NetworkInterfaceKind.Cellular, WindowsNetworkSource.ToKind(243, hardware: true));
        Assert.Equal(NetworkInterfaceKind.Cellular, WindowsNetworkSource.ToKind(244, hardware: true));
        Assert.Equal(NetworkInterfaceKind.Other, WindowsNetworkSource.ToKind(53, hardware: false));

        Assert.Null(WindowsNetworkSource.ToLinkSpeed(0));
        Assert.Null(WindowsNetworkSource.ToLinkSpeed(ulong.MaxValue));
        Assert.Equal(1_000_000_000UL, WindowsNetworkSource.ToLinkSpeed(1_000_000_000));
    }
}
