using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.Graphs;
using Helm.App.ViewModels.Network;

namespace Helm.App.Tests.Pages;

/// <summary>Analyze → Network activity rendered in the real window, with screenshots for review.</summary>
public sealed class ActivityPageViewTests
{
    [AvaloniaFact]
    public void Apps_view_shows_applications_and_the_selected_ones_traffic()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session());
        var page = window.Page;
        page.SelectedApp = page.Apps.Single(a => a.Name == "Firefox");
        ActivityWindow.Pump();
        ActivityWindow.Pump();

        var list = window.Find<ListBox>("AppList");
        Assert.Equal(page.Apps.Count, list.ItemCount);
        Assert.True(window.Fits(list));
        var graph = window.Find<TimeGraph>("AppTrafficGraph");
        Assert.True(graph.Bounds.Width > 300, $"Traffic graph is {graph.Bounds.Width} px wide");
        Assert.True(graph.Vertices.Count > 50, $"{graph.Vertices.Count} vertices");
        Assert.True(graph.SecondaryVertices.Count > 50);
        Assert.Equal("Firefox", window.Find<TextBlock>("SelectedAppTitle").Text);
        Assert.Equal(5, window.Find<ItemsControl>("SelectedConnectionList").ItemCount);
        // Host names of the demo come from its own table, never the real DNS.
        Assert.Contains(page.SelectedConnections, static c => c.HostText == "fra16s48-in-f14.1e100.net");
        Assert.Contains("active", window.Find<Button>("AppsViewButton").Classes);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Apps_view_without_per_app_traffic_shows_the_note_and_no_graph()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session(
            new DemoNetworkOptions(MeasuresTraffic: false, CanListBlocked: false)));

        var note = window.Find<Border>("TrafficNote");
        Assert.Contains("needs HELM running as administrator",
            ((TextBlock)note.Child!).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(window.Window.GetVisualDescendants().OfType<TimeGraph>(),
            static g => g.Name == "AppTrafficGraph" && g.IsEffectivelyVisible);
        Assert.True(window.Find<TextBlock>("TrafficNotMeasuredText").IsEffectivelyVisible);
        Assert.Matches(@"^11 apps · \d+ remote endpoints in the last 24 h$", window.Find<TextBlock>("AppCountText").Text);
        ActivityWindow.Pump();
        var countText = window.Find<TextBlock>("AppCountText");
        Assert.True(countText.Bounds.Width >= countText.DesiredSize.Width - 0.5, $"{countText.Bounds}");
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Connections_view_lists_every_socket()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session());
        window.Click(window.Find<Button>("ConnectionsViewButton"));

        Assert.True(window.Page.IsConnectionsView);
        var list = window.Find<ListBox>("ConnectionList");
        Assert.Equal(21, list.ItemCount);
        Assert.True(window.Fits(list));
        Assert.Matches(@"^21 sockets", window.Find<TextBlock>("ConnectionCountText").Text);

        window.Click(window.Find<Button>("ConnectionStateHeader"));
        Assert.Equal("STATE ↑", window.Page.Connections.StateColumn.Text);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Firewall_view_shows_rules_and_blocked_connections()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session());
        window.Click(window.Find<Button>("FirewallViewButton"));

        Assert.True(window.Page.IsFirewallView);
        // The test session plays Windows on every OS.
        Assert.Equal("Windows Defender Firewall", window.Find<TextBlock>("FirewallNameText").Text);
        Assert.Equal("on", window.Find<TextBlock>("FirewallStateText").Text);
        Assert.Equal(1, window.Find<ListBox>("RuleList").ItemCount);
        Assert.Equal(5, window.Find<ListBox>("BlockedList").ItemCount);

        window.Click(window.Find<ToggleSwitch>("ShowAllRulesSwitch"));
        Assert.True(window.Page.Firewall.ShowAllRules);
        Assert.Equal(6, window.Find<ListBox>("RuleList").ItemCount);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Firewall_view_explains_that_blocked_connections_need_administrator_rights()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session(
            new DemoNetworkOptions(MeasuresTraffic: false, CanListBlocked: false)));
        window.Click(window.Find<Button>("FirewallViewButton"));

        var message = window.Find<TextBlock>("BlockedMessage");
        Assert.False(window.Page.Firewall.HasNotes); // the note shows once, where the list would be
        Assert.StartsWith("Listing blocked connections needs HELM running as administrator", message.Text,
            StringComparison.Ordinal);
        Assert.DoesNotContain(window.Window.GetVisualDescendants().OfType<ListBox>(),
            static l => l.Name == "BlockedList" && l.ItemCount > 0);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Block_confirmation_appears_over_the_page_and_blocks_on_confirm()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session());
        var page = window.Page;
        page.SelectedApp = page.Apps.Single(a => a.Name == "Firefox");
        ActivityWindow.Pump();

        window.Click(window.Find<Button>("BlockAppButton"));

        Assert.True(page.IsConfirming);
        var dialog = window.Find<Border>("ConfirmDialog");
        Assert.True(window.Fits(dialog));
        Assert.Contains("Block Firefox from the network?", window.Find<TextBlock>("ConfirmText").Text,
            StringComparison.Ordinal);
        Assert.True(window.Find<ToggleButton>("BlockOutboundToggle").IsChecked);
        Assert.False(window.Find<ToggleButton>("BlockInboundToggle").IsChecked);
        Screenshots.Save(window.Window);

        window.Click(window.Find<Button>("ConfirmChangeButton"));
        ActivityWindow.Pump();

        Assert.False(page.IsConfirming);
        Assert.Single(ActivityTestSupport.Firewall(window.Session).BlockCalls);
        Assert.Equal("Blocked Firefox (outgoing).", window.Find<TextBlock>("ActionMessageText").Text);
        Assert.True(window.Find<Button>("UnblockAppButton").IsEffectivelyVisible);
        Screenshots.Save(window.Window, "Block_confirmation_done");
    }

    [AvaloniaFact]
    public void The_row_block_button_appears_on_the_selected_row()
    {
        using var window = new ActivityWindow(ActivityTestSupport.Session());
        var list = window.Find<ListBox>("AppList");
        var selected = list.ContainerFromItem(window.Page.SelectedApp!)!;
        var other = list.ContainerFromIndex(list.SelectedIndex == 0 ? 1 : 0)!;

        Assert.Contains(selected.GetVisualDescendants().OfType<Button>(),
            static b => b.Classes.Contains("rowbutton") && b.IsEffectivelyVisible);
        Assert.DoesNotContain(other.GetVisualDescendants().OfType<Button>(),
            static b => b.Classes.Contains("rowbutton") && b.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Host_names_of_the_demo_resolve_from_its_table()
    {
        using var session = ActivityTestSupport.Session();
        Assert.IsAssignableFrom<IHostNameSource>(session);
        using var window = new ActivityWindow(session);
        window.Click(window.Find<Button>("ConnectionsViewButton"));
        ActivityWindow.Pump();

        Assert.Contains(window.Page.Connections.Rows, static r => r.HostText == "ext1-fra1.steamserver.net");
        Assert.Contains(window.Page.Connections.Rows, static r => r.HostText == HostName.UnresolvedText);
    }
}
