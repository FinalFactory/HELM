using Helm.App.Tests.Shell;
using Helm.App.ViewModels.Pages;
using Helm.Core.SystemInfo;

namespace Helm.App.Tests.Pages;

/// <summary>System → Services, Startup and Users: the common table (read, sort, filter, refresh) and service control.</summary>
public sealed class SystemListsTests
{
    private static ServicesPageViewModel Services(RecordingSession session)
    {
        var page = new ServicesPageViewModel(session, TestData.Inline, TestData.Inline);
        page.SetActive(true);
        return page;
    }

    [Fact]
    public void Services_are_read_when_the_page_is_shown_sorted_by_name()
    {
        using var session = new RecordingSession();
        using var page = new ServicesPageViewModel(session, TestData.Inline, TestData.Inline);
        Assert.True(page.IsLoading);
        Assert.False(page.ShowsTable);
        Assert.Equal("Reading …", page.MessageText);

        page.SetActive(true);

        Assert.False(page.IsLoading);
        Assert.True(page.ShowsTable);
        var all = session.GetServices()!;
        Assert.Equal(all.Count, page.Rows.Count);
        Assert.Equal(page.Rows.Select(r => r.DisplayName).Order(StringComparer.OrdinalIgnoreCase),
            page.Rows.Select(r => r.DisplayName));
        Assert.Equal("NAME ↑", page.NameColumn.Text);
        Assert.Matches(@"^\d+ services · \d+ running$", page.CountText);
    }

    [Fact]
    public void Sorting_by_state_puts_running_first_and_a_second_click_reverses()
    {
        using var session = new RecordingSession();
        using var page = Services(session);

        page.StateColumn.SortCommand.Execute(null);
        Assert.True(page.Rows[0].IsRunning);
        Assert.Equal("STATE ↑", page.StateColumn.Text);
        Assert.Equal("NAME", page.NameColumn.Text);

        page.StateColumn.SortCommand.Execute(null);
        Assert.False(page.Rows[0].IsRunning);
        Assert.Equal("STATE ↓", page.StateColumn.Text);

        page.PidColumn.SortCommand.Execute(null); // numbers start with the largest
        Assert.Equal(page.Rows.Max(r => r.Service.ProcessId), page.Rows[0].Service.ProcessId);
    }

    [Fact]
    public void The_filter_matches_names_states_and_pids_and_keeps_the_selection()
    {
        using var session = new RecordingSession();
        using var page = Services(session);
        var failed = page.Rows.Single(r => r.IsFailed);
        page.SelectedRow = failed;

        page.FilterText = "failed";
        Assert.Equal([failed.Name], page.Rows.Select(r => r.Name));
        Assert.StartsWith("1 of ", page.CountText, StringComparison.Ordinal);
        Assert.Same(failed, page.SelectedRow);

        var running = session.GetServices()!.First(s => s.ProcessId is not null);
        page.FilterText = running.ProcessId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(page.Rows, r => r.Name == running.Name);
        Assert.Null(page.SelectedRow);

        page.FilterText = "no such service";
        Assert.True(page.HasNoMatches);
    }

    [Fact]
    public void Stopping_a_service_asks_first_then_reports_and_rereads()
    {
        using var session = new RecordingSession();
        using var page = Services(session);
        var spooler = page.Rows.First(r => r.IsRunning && !IsProtected(r.Name));
        page.SelectedRow = spooler;
        Assert.True(page.CanControl);
        Assert.True(page.CanStop);
        Assert.False(page.CanStart);

        page.RequestStopCommand.Execute(null);
        Assert.True(page.IsConfirming);
        Assert.StartsWith("Stop " + spooler.DisplayName, page.ConfirmText, StringComparison.Ordinal);
        Assert.Equal("Stop", page.ConfirmButtonText);
        Assert.Equal(ServiceState.Running, session.GetServices()!.Single(s => s.Name == spooler.Name).State);

        page.ConfirmActionCommand.Execute(null);

        Assert.False(page.IsConfirming);
        Assert.False(page.ActionFailed);
        Assert.StartsWith("Stopped " + spooler.DisplayName, page.ActionMessage, StringComparison.Ordinal);
        Assert.Equal(ServiceState.Stopped, session.GetServices()!.Single(s => s.Name == spooler.Name).State);
        // Re-read: the selected row shows the new state and offers Start.
        Assert.Equal("stopped", page.SelectedRow!.StateText);
        Assert.True(page.CanStart);
    }

    [Fact]
    public void A_refused_action_shows_the_system_message()
    {
        using var session = new RecordingSession();
        using var page = Services(session);
        page.SelectedRow = page.Rows.Single(r => IsProtected(r.Name));

        page.RequestStopCommand.Execute(null);
        page.ConfirmActionCommand.Execute(null);

        Assert.True(page.ActionFailed);
        Assert.StartsWith("Access is denied.", page.ActionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Cancel_or_another_selection_drops_the_confirmation()
    {
        using var session = new RecordingSession();
        using var page = Services(session);
        page.SelectedRow = page.Rows.First(r => r.IsRunning);
        page.RequestStopCommand.Execute(null);
        page.CancelActionCommand.Execute(null);
        Assert.False(page.IsConfirming);

        page.RequestStopCommand.Execute(null);
        page.SelectedRow = page.Rows.First(r => r.IsStopped);
        Assert.False(page.IsConfirming);
    }

    [Fact]
    public void A_session_without_lists_explains_instead_of_an_empty_table()
    {
        using var fake = TestData.Session();
        using var session = new HistoryTestSession(fake); // implements none of the system lists
        using var services = new ServicesPageViewModel(session, TestData.Inline, TestData.Inline);
        using var startup = new StartupPageViewModel(session, TestData.Inline, TestData.Inline);
        using var users = new UsersPageViewModel(session, TestData.Inline, TestData.Inline);
        services.SetActive(true);
        startup.SetActive(true);
        users.SetActive(true);

        foreach (var page in new[] { services.MessageText, startup.MessageText, users.MessageText })
        {
            Assert.Contains("cannot be listed here", page, StringComparison.Ordinal);
        }

        Assert.True(services.IsUnsupported);
        Assert.False(services.ShowsTable);
        Assert.False(services.CanControl);
        Assert.Equal("Starting and stopping services is not available here.", services.ControlNote);
    }

    [Fact]
    public void Lists_are_read_again_while_shown_and_not_while_hidden()
    {
        using var session = new CountingSession();
        using var page = new UsersPageViewModel(session, TestData.Inline, TestData.Inline);
        page.SetActive(true);
        Assert.Equal(1, session.UserReads);

        session.Inner.Advance(5);
        Assert.Equal(1, session.UserReads);
        session.Inner.Advance(5);
        Assert.Equal(2, session.UserReads);

        page.SetActive(false);
        session.Inner.Advance(30);
        Assert.Equal(2, session.UserReads);

        page.RefreshCommand.Execute(null);
        Assert.Equal(3, session.UserReads);
    }

    [Fact]
    public void Startup_programs_show_where_and_for_whom_enabled_first_by_state()
    {
        using var session = new RecordingSession();
        using var page = new StartupPageViewModel(session, TestData.Inline, TestData.Inline);
        page.SetActive(true);

        Assert.Equal(session.GetStartupItems()!.Count, page.Rows.Count);
        Assert.Matches(@"^\d+ programs · \d+ enabled$", page.CountText);
        page.StateColumn.SortCommand.Execute(null);
        Assert.True(page.Rows[0].IsEnabled);
        Assert.False(page.Rows[^1].IsEnabled);
        Assert.Contains(page.Rows, r => r.ScopeText == "all users");
        Assert.Contains(page.Rows, r => r.ScopeText == "user");

        page.SelectedRow = page.Rows[0];
        Assert.True(page.HasSelection);
    }

    [Fact]
    public void Users_show_state_terminal_and_logon_time()
    {
        using var session = new RecordingSession();
        using var page = new UsersPageViewModel(session, TestData.Inline, TestData.Inline);
        page.SetActive(true);

        Assert.Equal(session.GetUserSessions()!.Count, page.Rows.Count);
        Assert.Contains(page.Rows, r => r.IsActive && r.StateText == "active");
        Assert.All(page.Rows, r => Assert.Contains(" ago", r.LogonText, StringComparison.Ordinal));
        page.LogonColumn.SortCommand.Execute(null);
        Assert.Equal(page.Rows.Max(r => r.Session.LogonTime), page.Rows[0].Session.LogonTime);
    }

    private static bool IsProtected(string name) => name is "MpsSvc" or "firewalld.service";

    /// <summary>Counts list reads (users) on top of the demo session.</summary>
    private sealed class CountingSession() : IDisposable, Runtime.IHelmSession
    {
        private readonly RecordingSession _session = new();

        public RecordingSession Inner => _session;

        public int UserReads { get; private set; }

        public IReadOnlyList<UserSession>? GetUserSessions()
        {
            UserReads++;
            return _session.GetUserSessions();
        }

        public string PlatformName => _session.PlatformName;
        public Core.Platform.IHostInfo? Host => _session.Host;
        public Runtime.CollectorInfo Collector => _session.Collector;
        public Core.Sensors.SensorSnapshot Latest => _session.Latest;
        public Core.History.IHistoryReader History => _session.History;
        public Core.Processes.ProcessSnapshot Processes => _session.Processes;
        public Core.Processes.IProcessHistory ProcessHistory => _session.ProcessHistory;
        public Core.Processes.IProcessControl? ProcessControl => null;
        public IReadOnlyList<string> Diagnostics => [];
        public IReadOnlyList<Runtime.ModuleState> Modules => _session.Modules;
        public Runtime.Settings.HelmSettings Settings => _session.Settings;
        public IReadOnlyList<Runtime.AlertEvent> Alerts => [];

        public bool ProcessesVisible { get; set; }

        public event Action? SampleArrived
        {
            add => _session.SampleArrived += value;
            remove => _session.SampleArrived -= value;
        }

        public event Action? ProcessesUpdated
        {
            add { }
            remove { }
        }

        public event Action? SettingsChanged
        {
            add { }
            remove { }
        }

        public event Action<Runtime.AlertEvent>? AlertChanged
        {
            add { }
            remove { }
        }

        public IDisposable RequestSensor(Core.Sensors.SensorId sensor) => _session.RequestSensor(sensor);

        public void SetInteractive(bool interactive)
        {
        }

        public void SampleNow()
        {
        }

        public IReadOnlyList<Core.Sensors.ProviderStatus> GetProviderStatuses() => [];

        public Core.Sensors.SamplerStatistics GetStatistics() => _session.GetStatistics();

        public Runtime.ResourceUsage GetResourceUsage() => _session.GetResourceUsage();

        public Runtime.ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled) =>
            _session.ApplyModules(enabled);

        public Runtime.SettingsApplyResult ApplySettings(Runtime.Settings.HelmSettings settings) =>
            _session.ApplySettings(settings);

        public void Dispose() => _session.Dispose();
    }
}
