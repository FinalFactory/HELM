using Helm.App.ViewModels;
using Helm.App.ViewModels.Alerts;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Shell;

public sealed class AlertCenterTests
{
    /// <summary>Captures the toast timer instead of running it.</summary>
    private sealed class FakeScheduler
    {
        public List<(TimeSpan Delay, Action Action, Cancel Token)> Scheduled { get; } = [];

        public Cancel Schedule(TimeSpan delay, Action action)
        {
            var token = new Cancel();
            Scheduled.Add((delay, action, token));
            return token;
        }

        public void RunLast()
        {
            var last = Scheduled[^1];
            if (!last.Token.Cancelled)
            {
                last.Action();
            }
        }

        public sealed class Cancel : IDisposable
        {
            public bool Cancelled { get; private set; }

            public void Dispose() => Cancelled = true;
        }
    }

    private static AlertEvent Alert(RecordingSession session, string rule, double value, int startedMinutesAgo,
        int? endedMinutesAgo = null)
    {
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        return new AlertEvent(rule, rule == "cpu" ? "CPU busy" : rule, cpu.Id, value,
            TestData.Start.AddMinutes(-startedMinutesAgo),
            endedMinutesAgo is { } ended ? TestData.Start.AddMinutes(-ended) : null);
    }

    [Fact]
    public void The_indicator_is_quiet_without_alerts_and_counts_firing_ones()
    {
        using var session = new RecordingSession();
        using var alerts = new AlertCenterViewModel(session, TestData.Inline, new FakeScheduler().Schedule);

        Assert.False(alerts.HasActive);
        Assert.Equal("no alerts", alerts.IndicatorText);
        Assert.True(alerts.IsEmpty);

        session.RaiseAlert(Alert(session, "cpu", 96.4, 2));
        Assert.Equal("1 alert", alerts.IndicatorText);
        session.RaiseAlert(Alert(session, "gpu", 91, 1));
        Assert.Equal("2 alerts", alerts.IndicatorText);
        Assert.True(alerts.HasActive);

        session.RaiseAlert(Alert(session, "gpu", 70, 1, endedMinutesAgo: 0));
        Assert.Equal(1, alerts.ActiveCount);
        Assert.Equal(2, alerts.Items.Count);
        Assert.True(alerts.Items[0].IsActive); // firing first
        Assert.StartsWith("ended ", alerts.Items[1].StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_starting_alert_shows_a_toast_that_hides_itself()
    {
        var settings = new HelmSettings();
        settings.Alerts.Rules.Add(new AlertRule
        {
            Id = "cpu", Name = "CPU busy", Sensor = "role:CpuTotalUtilization", Threshold = 90, DurationSeconds = 60,
        });
        using var session = new RecordingSession(settings: settings);
        var scheduler = new FakeScheduler();
        using var alerts = new AlertCenterViewModel(session, TestData.Inline, scheduler.Schedule);

        session.RaiseAlert(Alert(session, "cpu", 96.4, 2));

        Assert.True(alerts.Toast.IsVisible);
        var shown = alerts.Toast.Alert!;
        Assert.Equal("CPU busy", shown.RuleName);
        Assert.Equal("96.4 %", shown.ValueText);
        Assert.Equal("above 90.0 % for 1 min", shown.ConditionText);
        Assert.Equal(AlertCenterViewModel.ToastDuration, scheduler.Scheduled.Single().Delay);

        scheduler.RunLast();
        Assert.False(alerts.Toast.IsVisible);
    }

    [Fact]
    public void Ending_alerts_do_not_toast_and_end_the_toast_of_the_same_alert()
    {
        using var session = new RecordingSession();
        var scheduler = new FakeScheduler();
        using var alerts = new AlertCenterViewModel(session, TestData.Inline, scheduler.Schedule);
        var started = Alert(session, "cpu", 96.4, 2);

        session.RaiseAlert(started);
        Assert.True(alerts.Toast.IsVisible);
        session.RaiseAlert(started with { Ended = TestData.Start, Value = 40 });

        Assert.False(alerts.Toast.IsVisible);
        Assert.True(scheduler.Scheduled[0].Token.Cancelled);
    }

    [Fact]
    public void The_list_opens_and_closes_from_the_indicator()
    {
        using var session = new RecordingSession();
        using var alerts = new AlertCenterViewModel(session, TestData.Inline, new FakeScheduler().Schedule);

        alerts.ToggleListCommand.Execute(null);
        Assert.True(alerts.IsListOpen);
        alerts.ToggleListCommand.Execute(null);
        Assert.False(alerts.IsListOpen);
    }

    [Fact]
    public void Alert_texts_use_the_catalog_name_and_the_display_units()
    {
        var settings = new HelmSettings();
        settings.Display.TemperatureUnit = TemperatureUnit.Fahrenheit;
        using var session = new RecordingSession(settings: settings);
        using var alerts = new AlertCenterViewModel(session, TestData.Inline, new FakeScheduler().Schedule);
        var temperature = session.Latest.Catalog.FindFirst(SensorRole.CpuPackageTemperature)!;

        session.RaiseAlert(new AlertEvent("hot", "Hot CPU", temperature.Id, 90, TestData.Start, null));

        Assert.Equal("194.0 °F", alerts.Items[0].ValueText);
        Assert.NotEqual(temperature.Id.Value, alerts.Items[0].SensorName);
    }
}

public sealed class ShellStatusTests
{
    private sealed class NoTimer : IDisposable
    {
        public void Dispose()
        {
        }
    }

    [Fact]
    public void Status_bar_names_the_collector_and_the_history_span_from_the_settings()
    {
        using var session = new RecordingSession();
        using var shell = new MainViewModel(session, TestData.Inline, new TestRestart().Restart,
            static (_, _) => new NoTimer());

        Assert.Equal("collector: in-process · not elevated", shell.CollectorText);
        Assert.Equal("history 24 h", shell.HistoryText);

        session.Collector = new CollectorInfo(CollectorKind.Remote, true, "service (pid 4120)");
        session.EditFile(static s => s.History.Tier2Buckets = 360);

        Assert.Equal("collector: service (pid 4120) · elevated", shell.CollectorText);
        Assert.Equal("history 12 h", shell.HistoryText);

        session.EditFile(static s => s.History.Enabled = false);
        Assert.Equal("history off", shell.HistoryText);
    }

    [Fact]
    public void Demo_sessions_show_their_description()
    {
        using var session = TestData.Session();
        using var shell = new MainViewModel(session, TestData.Inline, new TestRestart().Restart,
            static (_, _) => new NoTimer());

        Assert.Equal("demo data", shell.CollectorText);
    }

    [Fact]
    public void Settings_page_from_the_shell_restarts_through_the_shell_service()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        using var shell = new MainViewModel(session, TestData.Inline, restart.Restart, static (_, _) => new NoTimer());

        shell.OpenSettings();
        var settings = Assert.IsType<Helm.App.ViewModels.Pages.SettingsPageViewModel>(shell.CurrentPage);
        settings.Modules.Rows[1].IsEnabled = false;
        settings.Modules.RestartAndApplyCommand.Execute(null);

        Assert.Single(restart.Launches);
    }
}
