using Helm.App.DesignData;
using Helm.App.Services;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Palette;
using Helm.App.ViewModels.Settings;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Shell;

/// <summary>The collector note, "Restart and apply" with a separate collector, time axes, severity and the demo session.</summary>
public sealed class ShellAdditionsTests
{
    private sealed class NoTimer : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private static readonly string[] TimeAxisPages = ["overview", "performance", "network", "storage", "history", "power"];

    private static MainViewModel Shell(IHelmSession session, TestRestart? restart = null, string? note = null) =>
        new(session, TestData.Inline, (restart ?? new TestRestart()).Restart, static (_, _) => new NoTimer(), note,
            TestData.Inline);

    [Fact]
    public void An_in_process_fallback_shows_its_reason_with_the_collector()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session, note: "service not running");

        Assert.Equal("collector: in-process · not elevated · service not running", shell.CollectorText);
        Assert.Equal("Sampling inside the app: service not running", shell.CollectorTip);
        Assert.True(shell.HasCollectorNote);

        // Once a collector is connected (a reconnect), the note no longer applies.
        session.Collector = new CollectorInfo(CollectorKind.Remote, false, "session (pid 812)");
        session.EditFile(static _ => { });
        Assert.Equal("collector: session (pid 812) · not elevated", shell.CollectorText);
        Assert.Null(shell.CollectorTip);
    }

    [Fact]
    public void A_long_fallback_reason_is_shortened_in_the_status_bar_and_complete_in_the_tooltip()
    {
        using var session = new RecordingSession();
        const string Note = "collector not started: helm-collector not found next to the app";
        using var shell = Shell(session, note: Note);

        Assert.Equal("collector: in-process · not elevated · fallback", shell.CollectorText);
        Assert.Equal("Sampling inside the app: " + Note, shell.CollectorTip);
    }

    [Fact]
    public void Restart_and_apply_restarts_a_separate_collector_instead_of_the_app()
    {
        using var session = new RecordingSession { CanRestartCollector = true };
        var restart = new TestRestart();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "");
        var nvml = page.Modules.Rows[1];
        nvml.IsEnabled = false;

        Assert.True(page.Modules.ShowRestartAndApply);
        Assert.Equal("Restart collector and apply", page.Modules.RestartAndApplyText);
        page.Modules.RestartAndApplyCommand.Execute(null);

        Assert.Equal(1, session.CollectorRestarts);
        Assert.Empty(restart.Launches);
        Assert.Equal(0, restart.Shutdowns);
        Assert.Equal([PendingChangesViewModel.CollectorRestartingMessage], page.Modules.Messages);
        Assert.Null(page.Modules.RestartNote);
    }

    [Fact]
    public void A_collector_that_refuses_to_restart_says_why_and_the_app_stays()
    {
        using var session = new RecordingSession
        {
            CanRestartCollector = true, RestartRefusal = "This collector does not accept changes from clients.",
        };
        var restart = new TestRestart();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "");
        page.Modules.Rows[1].IsEnabled = false;

        page.Modules.RestartAndApplyCommand.Execute(null);

        Assert.Equal(0, session.CollectorRestarts);
        Assert.Empty(restart.Launches); // the collector holds the modules: restarting the app would not help
        Assert.Equal(["The collector did not restart: This collector does not accept changes from clients."],
            page.Modules.Errors);
        Assert.DoesNotContain(PendingChangesViewModel.CollectorRestartingMessage, page.Modules.Messages);
    }

    [Fact]
    public void Without_a_restartable_collector_the_app_restarts()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "");
        Assert.Equal("Restart HELM and apply", page.Draft.RestartAndApplyText);
        Assert.Equal("Restart HELM", page.Draft.RestartNowText);

        page.Modules.Rows[1].IsEnabled = false;
        page.Modules.RestartAndApplyCommand.Execute(null);

        Assert.Equal(0, session.CollectorRestarts);
        Assert.Single(restart.Launches);
    }

    [Fact]
    public void The_palette_toggle_switches_every_page_with_a_time_axis()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);
        var modes = TimeAxisPages
            .Select(key =>
            {
                shell.Navigate(key);
                return Assert.IsAssignableFrom<ITimeAxisMode>(shell.CurrentPage);
            }).ToList();
        Assert.All(modes, static m => Assert.True(m.IsLogarithmic));

        shell.ToggleTimeAxis();
        Assert.All(modes, static m => Assert.False(m.IsLogarithmic));
        Assert.False(((PerformancePageViewModel)modes[1]).Context.IsLogarithmic);
        Assert.False(((PowerPageViewModel)modes[5]).Context.IsLogarithmic);
        // The History page keeps its choice in the settings.
        Assert.False(session.Settings.Display.HistoryLogarithmic);

        shell.ToggleTimeAxis();
        Assert.All(modes, static m => Assert.True(m.IsLogarithmic));
    }

    [Fact]
    public void A_critical_alert_turns_the_indicator_red_and_the_toast_says_critical()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session);
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;

        session.RaiseAlert(new AlertEvent("w", "Warm", cpu.Id, 80, TestData.Start, null));
        Assert.True(shell.Alerts.HasActiveWarning);
        Assert.False(shell.Alerts.HasActiveCritical);
        Assert.Equal("ALERT", shell.Alerts.Toast.Alert!.SeverityLabel);

        session.RaiseAlert(new AlertEvent("c", "Hot", cpu.Id, 99, TestData.Start, null, AlertSeverity.Critical));
        Assert.True(shell.Alerts.HasActiveCritical);
        Assert.False(shell.Alerts.HasActiveWarning);
        Assert.Equal("CRITICAL", shell.Alerts.Toast.Alert!.SeverityLabel);
        Assert.True(shell.Alerts.Items[0].IsActiveCritical || shell.Alerts.Items[1].IsActiveCritical);
    }

    [Fact]
    public void The_rule_editor_sets_the_severity_of_a_new_rule()
    {
        using var session = new RecordingSession();
        using var page = new SettingsPageViewModel(session, TestData.Inline, new TestRestart().Restart, () => "");
        var rules = page.Alerts.Rules;
        rules.AddCommand.Execute(null);
        var editor = rules.Editor!;
        Assert.True(editor.Severities[0].IsSelected); // warning by default

        editor.Name = "Hot";
        editor.SensorText = "role:CpuPackageTemperature";
        editor.ThresholdText = "95";
        editor.Severities[1].SelectCommand.Execute(null);
        editor.SaveCommand.Execute(null);
        page.Draft.ApplyCommand.Execute(null);

        Assert.Equal(AlertSeverity.Critical, Assert.Single(session.Settings.Alerts.Rules).Severity);
        Assert.Equal("critical", rules.Rows[0].SeverityText);
    }

    [Fact]
    public void The_notices_ship_next_to_the_app()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
        Assert.True(File.Exists(path), path);
        Assert.StartsWith("# Third-party notices", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Demo_alerts_fire_and_end_on_a_script_with_both_severities()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = new FakeSession(new FakeSessionOptions { Time = time, Scripted = true });
        var changes = new List<AlertEvent>();
        var incidents = 0;
        session.AlertChanged += changes.Add;
        session.IncidentRecorded += _ => incidents++;

        for (var i = 0; i < 90; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            session.Tick();
        }

        Assert.Equal(["CPU busy", "CPU busy", "GPU hot", "GPU hot"], changes.Select(static c => c.RuleName));
        Assert.Equal([true, false, true, false], changes.Select(static c => c.IsActive));
        Assert.Equal(AlertSeverity.Critical, changes[2].Severity);
        Assert.Equal(1, incidents); // the critical alert records an incident, like the collector
        Assert.Contains(session.Settings.Alerts.Rules, static r => r.Id == "demo-gpu" && r.Severity == AlertSeverity.Critical);
        Assert.All(session.Alerts, static a => Assert.False(a.IsActive));
    }

    [Fact]
    public void Demo_modules_switch_and_the_native_one_waits_for_a_restart()
    {
        using var session = TestData.Session();
        Assert.Contains(session.Modules, static m => m.Info.RequiresRestartToUnload && m.Loaded);
        Assert.Contains(session.Modules, static m => !m.Enabled);

        var result = session.ApplyModules(new Dictionary<string, bool> { ["nvml"] = false, ["sensors"] = true });

        Assert.True(result.RestartRecommended);
        var nvml = session.Modules.Single(static m => m.Info.Id == "nvml");
        Assert.True(nvml.RestartPending);
        Assert.False(nvml.Loaded);
        Assert.True(session.Modules.Single(static m => m.Info.Id == "sensors").Loaded);
        Assert.False(session.Settings.Modules.Enabled["nvml"]);
    }

    [Fact]
    public void Demo_processes_fill_every_field_plausibly()
    {
        using var session = TestData.Session();
        var snapshot = session.Processes;

        Assert.True(snapshot.Fields.HasFlag(ProcessFields.PrivateBytes | ProcessFields.HandleCount | ProcessFields.IoBytes));
        var unity = snapshot.Processes.First(static p => p.Name == "Unity Editor");
        Assert.True(unity.HandleCount > 100);
        Assert.True(unity.IoReadRate > 0 && unity.IoWriteRate > 0 && unity.IoWriteRate < unity.IoReadRate);
        Assert.True(unity.WorkingSetBytes > unity.PrivateBytes);
        Assert.StartsWith("/opt/unity/Editor/Unity", unity.CommandLine, StringComparison.Ordinal);
        Assert.Contains(snapshot.Processes, static p => p.CommandLine is null); // kernel threads
    }
}
