using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Helm.App.Graphs;
using Helm.App.ViewModels.Pages;

namespace Helm.App.Tests.Pages;

public sealed class NetworkPageViewTests
{
    [AvaloniaFact]
    public void Network_page_renders_interfaces_and_totals()
    {
        using var window = new PageWindow(new PageFakeSession(new PageFakeOptions { NetworkExtra = true }), "network");
        window.Session.Tick(2);
        PageWindow.Pump();

        var receive = window.Find<TimeGraph>("ReceiveGraph");
        var send = window.Find<TimeGraph>("SendGraph");
        Assert.True(receive.Bounds.Width > 400, $"Receive graph is {receive.Bounds.Width} px wide");
        Assert.True(receive.Columns.Count > 300);
        Assert.Same(receive.CursorModel, send.CursorModel);
        Assert.Equal(3, window.Find<ListBox>("InterfaceList").ItemCount);
        Assert.False(window.Find<TextBlock>("EmptyText").IsVisible);
        Assert.True(window.Find<ItemsControl>("ExtraTiles").IsVisible);

        // The disconnected Wi-Fi row is dimmed, the others are not.
        var rows = window.Find<ListBox>("InterfaceList").GetRealizedContainers()
            .Select(c => c.GetVisualDescendantsOfType<Grid>().First(g => g.DataContext is NetworkInterfaceViewModel))
            .ToList();
        Assert.Equal([1, 0.45, 1], rows.Select(r => Math.Round(r.Opacity, 2)));
        Assert.True(window.Fits(window.Find<ListBox>("InterfaceList")));
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Network_page_with_demo_data()
    {
        var time = new Helm.App.DesignData.ManualTimeProvider(TestData.Start);
        var session = TestData.Session(time);
        using var window = new PageWindow(session, "network");
        time.Advance(TimeSpan.FromSeconds(1));
        session.Tick();
        PageWindow.Pump();

        var page = window.Page<NetworkPageViewModel>();
        Assert.NotEmpty(page.Interfaces);
        Assert.True(window.Fits(window.Find<ListBox>("InterfaceList")));
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Network_page_without_interfaces_explains()
    {
        using var window = new PageWindow(new PageFakeSession(new PageFakeOptions { Interfaces = false }), "network");

        var empty = window.Find<TextBlock>("EmptyText");
        Assert.True(empty.IsVisible);
        Assert.Contains("no network interfaces", empty.Text, StringComparison.Ordinal);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Network_time_axis_toggle_switches_both_graphs()
    {
        using var window = new PageWindow(new PageFakeSession(), "network");
        window.Click(window.Find<Button>("LinearButton"));

        Assert.Equal(TimeAxisMode.Linear, window.Find<TimeGraph>("ReceiveGraph").Axis.Mode);
        Assert.Equal(TimeAxisMode.Linear, window.Find<TimeGraph>("SendGraph").Axis.Mode);
        Assert.Contains("active", window.Find<Button>("LinearButton").Classes);
    }
}
