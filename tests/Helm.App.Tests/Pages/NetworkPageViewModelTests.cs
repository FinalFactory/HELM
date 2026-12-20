using System.Collections.Concurrent;
using Helm.App.ViewModels.Pages;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

public sealed class NetworkPageViewModelTests
{
    private static (PageFakeSession Session, NetworkPageViewModel Page) Create(PageFakeOptions? options = null)
    {
        var session = new PageFakeSession(options);
        var page = new NetworkPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        return (session, page);
    }

    [Fact]
    public void Lists_every_interface_with_kind_link_speed_and_rates()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.Equal(["Ethernet", "Wi-Fi", "Loopback"], page.Interfaces.Select(i => i.Name));
            Assert.Equal("3", page.InterfaceCountText);
            var ethernet = page.Interfaces[0];
            Assert.Equal("Ethernet", ethernet.KindText);
            Assert.Equal("Intel(R) Ethernet Controller I226-V", ethernet.Description);
            Assert.Equal("2.50 Gbit/s", ethernet.LinkSpeedText);
            Assert.EndsWith("bit/s", ethernet.ReceiveText, StringComparison.Ordinal);
            Assert.Equal(SensorId.Create(PageDeviceProvider.Ethernet, "receive"), ethernet.ReceiveSensor);
            Assert.StartsWith("Packets received ", ethernet.ExtraText, StringComparison.Ordinal);
            Assert.StartsWith("Intel(R) Ethernet Controller I226-V · Packets received ", ethernet.DetailText,
                StringComparison.Ordinal);
            Assert.Equal("", page.Interfaces[1].DetailText);
            Assert.False(page.IsEmpty);
        }
    }

    [Fact]
    public void Interfaces_without_traffic_and_link_are_down()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.False(page.Interfaces[0].IsDown);
            var wifi = page.Interfaces[1];
            Assert.True(wifi.IsDown);
            Assert.Equal(SensorFormatter.NotAvailable, wifi.LinkSpeedText);
            // Loopback has traffic but no link speed sensor: up, with a dash for the link.
            Assert.False(page.Interfaces[2].IsDown);
            Assert.Equal(SensorFormatter.NotAvailable, page.Interfaces[2].LinkSpeedText);
        }
    }

    [Fact]
    public void Totals_feed_the_graphs()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.Equal(new SensorId("net/receive"), page.ReceiveSensor);
            Assert.Equal(new SensorId("net/send"), page.SendSensor);
            Assert.Equal("Mbit/s", page.ReceiveUnit);
            Assert.Equal(session.Latest.Time, page.Now);
        }
    }

    [Fact]
    public void Rates_follow_the_network_unit_setting_live()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var settings = session.Settings;
            settings.Display.NetworkUnit = NetworkUnit.BytesPerSecond;
            session.ApplySettings(settings);

            Assert.Equal("298.0 MiB/s", page.Interfaces[0].LinkSpeedText);
            Assert.EndsWith("B/s", page.ReceiveUnit, StringComparison.Ordinal);
            Assert.EndsWith("B/s", page.FormatRate(1e6), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Platform_extras_on_the_network_component_appear_as_tiles()
    {
        var (session, page) = Create(new PageFakeOptions { NetworkExtra = true });
        using (session)
        using (page)
        {
            Assert.True(page.HasExtras);
            var tile = Assert.Single(page.Extras);
            Assert.Equal("TCP CONNECTIONS", tile.Label);
            Assert.Equal("214", tile.Value);
        }

        var (plainSession, plain) = Create();
        using (plainSession)
        using (plain)
        {
            Assert.False(plain.HasExtras);
        }
    }

    [Fact]
    public void A_platform_without_interfaces_explains_instead_of_an_empty_list()
    {
        var (session, page) = Create(new PageFakeOptions { Interfaces = false });
        using (session)
        using (page)
        {
            Assert.Empty(page.Interfaces);
            Assert.True(page.IsEmpty);
            Assert.Equal("This platform reports totals only, no network interfaces.", page.EmptyText);
        }
    }

    [Fact]
    public void Hidden_page_does_no_work_and_releases_on_demand_sensors()
    {
        var (session, page) = Create(new PageFakeOptions { OnDemandSensor = true });
        using (session)
        using (page)
        {
            Assert.Equal(1, page.RequestedSensorCount);
            Assert.Equal(1, session.OpenRequests);

            page.SetActive(false);
            Assert.Equal(0, session.OpenRequests);
            var updates = page.UpdateCount;
            session.Tick(3);
            Assert.Equal(updates, page.UpdateCount);

            page.SetActive(true);
            Assert.Equal(updates + 1, page.UpdateCount);
            Assert.Equal(1, session.OpenRequests);
            Assert.Equal(session.Latest.Time, page.Now);
        }
    }

    [Fact]
    public void Samples_are_coalesced()
    {
        var queue = new ConcurrentQueue<Action>();
        using var session = new PageFakeSession();
        using var page = new NetworkPageViewModel(session, queue.Enqueue);
        page.SetActive(true);
        var updates = page.UpdateCount;

        session.Tick(4);
        Assert.Single(queue);
        while (queue.TryDequeue(out var action))
        {
            action();
        }

        Assert.Equal(updates + 1, page.UpdateCount);
    }

    [Fact]
    public void Time_axis_toggle_switches_the_shared_axis()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.Equal(Graphs.TimeAxisMode.Logarithmic, page.Axis.Mode);
            page.SetLinearCommand.Execute(null);
            Assert.Equal(Graphs.TimeAxisMode.Linear, page.Axis.Mode);
        }
    }
}
