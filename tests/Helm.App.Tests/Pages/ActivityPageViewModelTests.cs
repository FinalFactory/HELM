using System.Net;
using Helm.App.DesignData;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Network;
using Helm.App.ViewModels.Pages;
using Helm.Core.Network;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

/// <summary>Analyze → Network activity: apps, selection, host names, connections, firewall changes and honest notes.</summary>
public sealed class ActivityPageViewModelTests
{
    /// <summary>The labels with "none" for a row without one, so they compare as plain strings.</summary>
    private static string[] Labels(IReadOnlyList<string?> paths) => [.. AppLocations.Labels(paths).Select(static l => l ?? "none")];

    [Fact]
    public void Applications_with_the_same_name_show_where_each_executable_lives()
    {
        // Two executables with the same name: a Store install and a user install.
        Assert.Equal(["Claude_1.0_x64__pzs8", "bin"], Labels(
            [@"C:\Program Files\WindowsApps\Claude_1.0_x64__pzs8\claude.exe", @"C:\Users\alice\.local\bin\claude.EXE"]));
        // Equal last folders: one more folder each.
        Assert.Equal([@"app-1\bin", @"app-2\bin"], Labels([@"C:\app-1\bin\x.exe", @"C:\app-2\bin\x.exe"]));
        Assert.Equal(["usr/bin", "tool/bin"], Labels(["/usr/bin/tool", "/opt/tool/bin/tool"]));
        // A row without a path (not running) cannot be placed; a single path needs no label.
        Assert.Equal(["none", "none"], Labels([@"C:\x\a.exe", null]));

        var key = OperatingSystem.IsWindows() ? @"C:\USERS\ALICE\.LOCAL\BIN\CLAUDE.EXE" : "/home/alice/.local/bin/claude";
        var row = new ActivityAppRowViewModel(key, "claude.exe", new TrafficSeries([]));
        Assert.Equal(key, row.PathToolTip); // not running: the key is the path
        row.Program = "claude-program";
        Assert.Equal("claude-program", row.PathToolTip);
        Assert.False(row.HasLocation);
    }

    [Fact]
    public void Apps_are_read_when_the_page_is_shown_busiest_first_with_chips()
    {
        using var session = ActivityTestSupport.Session();
        using var page = new ActivityPageViewModel(session, TestData.Inline, TestData.Inline, new TableResolver());
        Assert.True(page.IsLoading);
        Assert.Equal(0, page.ScanCount);

        page.SetActive(true);

        Assert.False(page.IsLoading);
        Assert.True(session.ProcessesVisible);
        Assert.Equal("IN RANGE ↓", page.RangeColumn.Text);
        Assert.Equal("Steam", page.Apps[0].Name);
        var totals = page.Apps.Select(static a => a.ReceivedBytes + a.SentBytes).Where(static t => !double.IsNaN(t)).ToList();
        Assert.Equal(totals.OrderDescending(), totals);
        Assert.Same(page.Apps[0], page.SelectedApp);

        var steam = page.Apps[0];
        Assert.True(steam.IsListening);
        Assert.False(steam.IsBlocked);
        Assert.NotEqual(SensorFormatter.NotAvailable, steam.ReceiveText);
        Assert.StartsWith("↓ ", steam.RangeText, StringComparison.Ordinal);
        Assert.Equal(DemoNetwork.ProgramOf("Steam"), steam.Program);

        var unity = page.Apps.Single(a => a.Name == "Unity Editor");
        Assert.True(unity.IsBlocked);

        // Sockets without a process show as "System"; their traffic is not known per app.
        var system = page.Apps.Single(a => a.AppKey == "system");
        Assert.Equal(SensorFormatter.NotAvailable, system.ReceiveText);
        Assert.Equal(SensorFormatter.NotAvailable, system.RangeText);
        Assert.False(system.CanBlock);
        Assert.Matches(@"^\d+ apps · \d+ remote endpoints in the last 24 h$", page.AppCountText);

        page.SetActive(false);
        Assert.False(session.ProcessesVisible);
    }

    [Fact]
    public void Sorting_by_rate_keeps_unknown_rates_last_in_both_directions()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);

        page.ReceiveColumn.SortCommand.Execute(null);
        Assert.Equal("RECEIVE ↓", page.ReceiveColumn.Text);
        var known = page.Apps.TakeWhile(static a => !double.IsNaN(a.ReceiveRate)).ToList();
        Assert.NotEmpty(known);
        Assert.Equal(known.Select(static a => a.ReceiveRate).OrderDescending(), known.Select(static a => a.ReceiveRate));
        Assert.True(double.IsNaN(page.Apps[^1].ReceiveRate));

        page.ReceiveColumn.SortCommand.Execute(null);
        Assert.Equal("RECEIVE ↑", page.ReceiveColumn.Text);
        Assert.False(double.IsNaN(page.Apps[0].ReceiveRate));
        Assert.True(double.IsNaN(page.Apps[^1].ReceiveRate));

        page.AppColumn.SortCommand.Execute(null);
        Assert.Equal(page.Apps.Select(static a => a.Name).Order(StringComparer.OrdinalIgnoreCase),
            page.Apps.Select(static a => a.Name));
    }

    [Fact]
    public void Without_per_app_traffic_the_page_says_why_and_shows_dashes_not_zeros()
    {
        using var session = ActivityTestSupport.Session(new DemoNetworkOptions(MeasuresTraffic: false));
        using var page = ActivityTestSupport.Page(session);

        Assert.False(page.MeasuresTraffic);
        // No live rates, but sockets are still mapped to applications by pid: with the fresh list, not one that can be
        // 30 s old (a process started since would read "PID n", a reused pid the wrong application).
        Assert.True(session.ProcessesVisible);
        Assert.True(page.HasTrafficNote);
        Assert.StartsWith("Per-app traffic needs HELM running as administrator (or the HELM service) on Windows",
            page.TrafficNote, StringComparison.Ordinal);
        Assert.All(page.Apps, a =>
        {
            Assert.Equal(SensorFormatter.NotAvailable, a.ReceiveText);
            Assert.Equal(SensorFormatter.NotAvailable, a.RangeText);
        });
        // Without byte counts, the busiest are those with the most remote endpoints.
        Assert.Equal(page.Apps.Select(static a => a.Remotes).OrderDescending(), page.Apps.Select(static a => a.Remotes));
        Assert.Equal(0, page.Traffic.GetRange(page.Apps[0].ReceiveSensor) is null ? 0 : 1);
    }

    [Fact]
    public void The_traffic_note_uses_the_sessions_own_diagnostic_when_it_has_one()
    {
        using var session = ActivityTestSupport.Session(new DemoNetworkOptions(MeasuresTraffic: false), "linux",
            ["Network activity: per-app traffic covers TCP only; this kernel lacks sock_diag."]);
        using var page = ActivityTestSupport.Page(session);

        Assert.Equal("Network activity: per-app traffic covers TCP only; this kernel lacks sock_diag.", page.TrafficNote);
    }

    [Fact]
    public void Without_connection_listing_the_page_says_so_and_still_shows_the_history()
    {
        using var session = ActivityTestSupport.Session(new DemoNetworkOptions(ListsConnections: false));
        using var page = ActivityTestSupport.Page(session);

        Assert.False(page.ListsConnections);
        Assert.True(page.HasConnectionsNote);
        Assert.Equal("Connections cannot be listed on this platform.", ActivityPageViewModel.ConnectionsUnavailableText);
        Assert.Empty(page.Connections.Rows);
        Assert.NotEmpty(page.Apps);
        Assert.All(page.Apps, static a => Assert.True(a.IsIdle));
    }

    [Fact]
    public void Selecting_an_app_shows_its_sockets_log_and_range_traffic()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        var firefox = page.Apps.Single(a => a.Name == "Firefox");

        page.SelectedApp = firefox;

        Assert.Equal(5, page.SelectedConnections.Count);
        Assert.All(page.SelectedConnections, c => Assert.Equal(firefox.AppKey, c.AppKey));
        Assert.Equal("established", page.SelectedConnections[0].StateText);
        Assert.Equal("5 open now", page.SelectedConnectionsText);
        Assert.Contains(page.SelectedLog, static l => !l.IsOpen);
        Assert.Contains(page.SelectedLog, static l => l.IsOpen && l.LastSeenText == "open");
        Assert.EndsWith("endpoints in the last 24 h", page.SelectedLogText, StringComparison.Ordinal);

        // The traffic graph has the whole range of the selected app, the other rows only their sparkline window.
        var range = page.Traffic.GetRange(firefox.ReceiveSensor);
        Assert.NotNull(range);
        Assert.True(range.Value.Newest - range.Value.Oldest > TimeSpan.FromHours(23));
        page.Refresh();
        var git = page.Traffic.GetRange(page.Apps.Single(a => a.Name == "git").ReceiveSensor);
        Assert.NotNull(git);
        Assert.True(git.Value.Newest - git.Value.Oldest <= ActivityPageViewModel.SparkWindow);
    }

    [Fact]
    public void Host_names_resolve_in_the_background_once_per_address_and_unknown_ones_stay_unresolved()
    {
        using var session = ActivityTestSupport.Session();
        var resolver = new TableResolver { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var page = ActivityTestSupport.Page(session, resolver);
        var google = page.Connections.Rows.First(r => r.RemoteText == "142.250.185.78:443");
        Assert.Equal(HostName.ResolvingText, google.HostText);
        var loopback = page.Connections.Rows.First(r => r.RemoteText == "127.0.0.1:56002");
        Assert.Equal("localhost", loopback.HostText);
        var listening = page.Connections.Rows.First(r => r.StateText == "listening");
        Assert.Equal(SensorFormatter.NotAvailable, listening.HostText);

        resolver.Gate.SetResult();
        Assert.True(SpinWait.SpinUntil(() => google.HostText == "fake-google.test", TimeSpan.FromSeconds(5)),
            google.HostText);
        var unknown = page.Connections.Rows.First(r => r.RemoteText == "151.101.1.140:443");
        Assert.True(SpinWait.SpinUntil(() => unknown.HostText == HostName.UnresolvedText, TimeSpan.FromSeconds(5)),
            unknown.HostText);

        // A second scan reuses the cache: no address is asked twice, loopback never.
        page.Refresh();
        lock (resolver.Calls)
        {
            Assert.Equal(resolver.Calls.Distinct().Count(), resolver.Calls.Count);
            Assert.DoesNotContain(IPAddress.Loopback, resolver.Calls);
        }

        Assert.Equal("fake-google.test", page.Connections.Rows.First(r => r.RemoteText == "142.250.185.78:443").HostText);
    }

    [Fact]
    public void A_lookup_that_takes_too_long_is_unresolved()
    {
        var resolver = new TableResolver { Gate = new TaskCompletionSource() };
        var cache = new HostNameCache(resolver, TestData.Inline, TimeSpan.FromMilliseconds(50));
        var resolved = new ManualResetEventSlim();
        cache.Resolved += resolved.Set;
        var address = IPAddress.Parse("142.250.185.78");

        Assert.Equal(HostNameState.Resolving, cache.Lookup(address).State);
        Assert.True(resolved.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(new HostName(HostNameState.Unresolved, null), cache.Lookup(address));
        Assert.Single(resolver.Calls);
    }

    [Fact]
    public void Lookups_never_start_on_the_calling_thread()
    {
        var resolver = new TableResolver();
        var queued = new QueuedWork();
        var cache = new HostNameCache(resolver, queued.Post);

        cache.Lookup(IPAddress.Parse("142.250.185.78"));
        cache.Lookup(IPAddress.Parse("155.133.248.39"));

        Assert.Empty(resolver.Calls);
        Assert.Equal(2, queued.Count);
        queued.RunAll();
        Assert.Equal(2, resolver.Calls.Count);
        Assert.Equal("fake-steam.test", cache.Lookup(IPAddress.Parse("155.133.248.39")).Text);
    }

    [Fact]
    public void Connections_view_sorts_and_filters()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        var table = page.Connections;
        Assert.Matches(@"^21 sockets · \d+ established · \d+ listening$", table.CountText);

        table.StateColumn.SortCommand.Execute(null);
        Assert.Equal("established", table.Rows[0].StateText);
        table.PidColumn.SortCommand.Execute(null);
        Assert.Equal(table.Rows.Max(static r => r.Connection.ProcessId), table.Rows[0].Connection.ProcessId);
        table.ReceivedColumn.SortCommand.Execute(null);
        Assert.Equal(SensorFormatter.NotAvailable, table.Rows[^1].ReceivedText);

        table.FilterText = "steam";
        Assert.All(table.Rows, static r => Assert.Equal("Steam", r.AppName));
        Assert.StartsWith("3 of 21 sockets", table.CountText, StringComparison.Ordinal);
        table.FilterText = "no such thing";
        Assert.True(table.HasNoMatches);
    }

    [Fact]
    public void Blocking_an_app_asks_first_then_adds_the_rules_and_refreshes()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        var firewall = ActivityTestSupport.Firewall(session);
        var firefox = page.Apps.Single(a => a.Name == "Firefox");
        Assert.True(page.RequestBlockCommand.CanExecute(firefox));

        page.RequestBlockCommand.Execute(firefox);

        Assert.Same(firefox, page.SelectedApp);
        Assert.True(page.IsConfirming);
        Assert.True(page.IsBlockConfirm);
        Assert.StartsWith("Block Firefox from the network?", page.ConfirmText, StringComparison.Ordinal);
        Assert.Equal(DemoNetwork.ProgramOf("Firefox"), page.ConfirmProgram);
        Assert.Contains("Windows asks for permission", page.ElevationHint, StringComparison.Ordinal);
        Assert.True(page.BlockOutbound);
        Assert.False(page.BlockInbound);
        Assert.Empty(firewall.BlockCalls);

        page.BlockInbound = true;
        var scans = page.ScanCount;
        page.ConfirmChangeCommand.Execute(null);

        Assert.False(page.IsConfirming);
        Assert.False(page.ActionFailed);
        Assert.Equal("Blocked Firefox (outgoing and incoming).", page.ActionMessage);
        Assert.Equal([(DemoNetwork.ProgramOf("Firefox"), FirewallDirection.Outbound),
            (DemoNetwork.ProgramOf("Firefox"), FirewallDirection.Inbound)], firewall.BlockCalls);
        Assert.True(page.ScanCount > scans);
        Assert.True(firefox.IsBlocked);
        Assert.Equal(2, page.Firewall.Rules.Count(r => r.Rule.Program == DemoNetwork.ProgramOf("Firefox")));
        Assert.False(page.RequestBlockSelectedCommand.CanExecute(null));
        Assert.True(page.RequestUnblockSelectedCommand.CanExecute(null));
    }

    [Fact]
    public void A_refused_block_shows_the_firewalls_reason_and_still_refreshes()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        ActivityTestSupport.Firewall(session).FailWith = "Access is denied.";
        var git = page.Apps.Single(a => a.Name == "git");

        page.RequestBlockCommand.Execute(git);
        var scans = page.ScanCount;
        page.ConfirmChangeCommand.Execute(null);

        Assert.True(page.ActionFailed);
        Assert.Equal("Could not block git: Access is denied.", page.ActionMessage);
        Assert.False(git.IsBlocked);
        Assert.True(page.ScanCount > scans);
    }

    [Fact]
    public void A_change_runs_off_the_ui_thread_and_shows_progress_until_it_returns()
    {
        using var session = ActivityTestSupport.Session();
        var queued = new QueuedWork();
        using var page = ActivityTestSupport.Page(session, background: queued.Post);
        queued.RunAll();
        var git = page.Apps.Single(a => a.Name == "git");

        page.RequestBlockCommand.Execute(git);
        page.ConfirmChangeCommand.Execute(null);

        Assert.True(page.IsActing);
        Assert.StartsWith("Blocking git …", page.ActionMessage, StringComparison.Ordinal);
        Assert.Contains("administrator prompt", page.ActionMessage, StringComparison.Ordinal);
        Assert.False(page.RequestBlockCommand.CanExecute(page.Apps[0]));
        Assert.Empty(ActivityTestSupport.Firewall(session).BlockCalls);

        queued.RunAll();

        Assert.False(page.IsActing);
        Assert.Single(ActivityTestSupport.Firewall(session).BlockCalls);
        Assert.Equal("Blocked git (outgoing).", page.ActionMessage);
    }

    [Fact]
    public void Confirming_needs_a_direction()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        page.RequestBlockCommand.Execute(page.Apps.Single(a => a.Name == "git"));

        page.BlockOutbound = false;
        Assert.False(page.ConfirmChangeCommand.CanExecute(null));
        page.BlockInbound = true;
        Assert.True(page.ConfirmChangeCommand.CanExecute(null));

        page.CancelChangeCommand.Execute(null);
        Assert.False(page.IsConfirming);
        Assert.Empty(ActivityTestSupport.Firewall(session).BlockCalls);
    }

    [Fact]
    public void Removing_a_helm_rule_from_the_firewall_view_unblocks_the_app()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        page.ShowFirewallCommand.Execute(null);
        Assert.True(page.IsFirewallView);
        var rule = Assert.Single(page.Firewall.Rules);
        Assert.True(rule.IsHelm);
        Assert.Equal("1 HELM rule · 6 in total", page.Firewall.RuleCountText);

        rule.RemoveCommand.Execute(null);
        Assert.True(page.IsConfirming);
        Assert.False(page.IsBlockConfirm);
        Assert.Equal("Remove block", page.ConfirmButtonText);
        Assert.Contains("\"HELM block · Unity Editor (outbound)\"", page.ConfirmText, StringComparison.Ordinal);

        page.ConfirmChangeCommand.Execute(null);

        Assert.Equal(["helm-1"], ActivityTestSupport.Firewall(session).RemoveCalls);
        Assert.Equal("Removed the block of Unity Editor.", page.ActionMessage);
        Assert.Empty(page.Firewall.Rules);
        Assert.Equal("HELM has not added any rules. Block an application from the Apps view.", page.Firewall.RulesMessage);
        Assert.False(page.Apps.Single(a => a.Name == "Unity Editor").IsBlocked);

        page.Firewall.ShowAllRules = true;
        Assert.Equal(5, page.Firewall.Rules.Count);
        Assert.False(page.Firewall.Rules[0].RemoveCommand.CanExecute(null));
    }

    [Fact]
    public void Removing_the_block_of_the_selected_app_removes_its_helm_rules()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        page.SelectedApp = page.Apps.Single(a => a.Name == "Unity Editor");
        Assert.False(page.RequestBlockSelectedCommand.CanExecute(null));

        page.RequestUnblockSelectedCommand.Execute(null);
        page.ConfirmChangeCommand.Execute(null);

        Assert.Equal(["helm-1"], ActivityTestSupport.Firewall(session).RemoveCalls);
        Assert.False(page.SelectedApp!.IsBlocked);
    }

    [Fact]
    public void Blocked_connections_are_listed_or_the_page_says_why_not()
    {
        using var listing = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(listing);
        page.ShowFirewallCommand.Execute(null);
        Assert.True(page.Firewall.HasBlocked);
        Assert.Equal("5 in the last 24 h", page.Firewall.BlockedCountText);
        Assert.Equal("Unity Editor", page.Firewall.Blocked[0].ProgramText);
        Assert.Equal("unknown program", page.Firewall.Blocked[1].ProgramText);

        using var notElevated = ActivityTestSupport.Session(new DemoNetworkOptions(CanListBlocked: false));
        using var limited = ActivityTestSupport.Page(notElevated);
        limited.ShowFirewallCommand.Execute(null);
        Assert.False(limited.Firewall.HasBlocked);
        Assert.StartsWith("Listing blocked connections needs HELM running as administrator",
            limited.Firewall.BlockedMessage, StringComparison.Ordinal);

        using var none = ActivityTestSupport.Session(new DemoNetworkOptions(HasFirewall: false));
        using var without = ActivityTestSupport.Page(none);
        Assert.True(without.Firewall.IsUnavailable);
        Assert.False(without.CanChangeFirewall);
        Assert.False(without.RequestBlockCommand.CanExecute(without.Apps[0]));
    }

    [Fact]
    public async Task A_session_without_a_firewall_refuses_changes_through_the_helper()
    {
        using var session = new RecordingSession();
        var (ok, failure) = await FirewallActions.BlockProgramAsync(session, "/usr/bin/git", FirewallDirection.Outbound);
        Assert.False(ok);
        Assert.Equal("The firewall cannot be changed from here.", failure);

        using var demo = ActivityTestSupport.Session();
        Assert.Equal((true, (string?)null),
            await FirewallActions.BlockProgramAsync(demo, "/usr/bin/git", FirewallDirection.Inbound));
        var rules = demo.GetFirewallRules()!;
        var id = rules[^1].Id;
        Assert.Equal((true, (string?)null), await FirewallActions.RemoveRuleAsync(demo, id));
        Assert.False((await FirewallActions.RemoveRuleAsync(demo, "{demo-1}")).Ok);
    }

    [Fact]
    public void The_page_scans_at_its_interval_while_shown_and_not_at_all_while_hidden()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = ActivityTestSupport.Session(time: time);
        using var page = ActivityTestSupport.Page(session);
        var scans = page.ScanCount;

        time.Advance(TimeSpan.FromSeconds(1));
        session.Tick();
        Assert.Equal(scans, page.ScanCount);

        time.Advance(page.ScanInterval);
        session.Tick();
        Assert.Equal(scans + 1, page.ScanCount);

        page.SetActive(false);
        time.Advance(page.ScanInterval * 3);
        session.Tick();
        Assert.Equal(scans + 1, page.ScanCount);
    }

    [Fact]
    public void The_range_changes_the_axis_and_rereads()
    {
        using var session = ActivityTestSupport.Session();
        using var page = ActivityTestSupport.Page(session);
        Assert.Equal(TimeSpan.FromHours(24), page.Axis.Span);
        Assert.Equal("Max · 24 h", page.MaxRangeLabel);
        var scans = page.ScanCount;

        page.SetHourRangeCommand.Execute(null);

        Assert.True(page.IsHourRange);
        Assert.Equal(TimeSpan.FromHours(1), page.Axis.Span);
        Assert.Equal("last 1 h", page.RangeText);
        Assert.Equal(scans + 1, page.ScanCount);
        Assert.Matches(@"in the last 1 h$", page.AppCountText);

        page.SetLinearCommand.Execute(null);
        Assert.Equal(Graphs.TimeAxisMode.Linear, page.Axis.Mode);
    }

    [Fact]
    public void Network_activity_is_in_the_analyze_group_and_the_palette_opens_its_views()
    {
        using var session = ActivityTestSupport.Session();
        using var shell = new MainViewModel(session, TestData.Inline, background: TestData.Inline);
        var analyze = shell.Groups.Single(g => g.Title == "ANALYZE");
        Assert.Contains(analyze.Items, static i => i.Key == "activity" && i.Title == "Network activity");

        shell.Palette.Query = "firewall";
        var command = shell.Palette.Results.First(r => r.Title == "Show firewall");
        command.RunCommand.Execute(null);

        var page = Assert.IsType<ActivityPageViewModel>(shell.CurrentPage);
        Assert.True(page.IsFirewallView);
        Assert.True(page.Firewall.HasFirewall);
    }
}
