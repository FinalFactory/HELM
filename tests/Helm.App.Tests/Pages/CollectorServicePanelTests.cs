using Helm.App.Services;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Settings;
using Helm.Ipc.CollectorService;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

public sealed class CollectorServicePanelTests
{
    [Fact]
    public void Switching_run_mode_shows_matching_service_actions_and_runs_full_lifecycle()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        var manager = new FakeServiceManager();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "",
            manager, TestData.Inline);
        var panel = page.CollectorService;
        var runMode = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "collection.run_mode");

        // Default: WithUi, nothing installed.
        Assert.Equal("IN-PROCESS", panel.StatusBadge);
        Assert.False(panel.ShowInstall);
        Assert.False(panel.ShowUninstall);

        // Select AlwaysOn -> offers Install service + AcceptChanges checkbox.
        runMode.Options[2].SelectCommand.Execute(null);
        Assert.Equal("SYSTEM SERVICE", panel.Heading);
        Assert.Equal("NOT INSTALLED", panel.StatusBadge);
        Assert.True(panel.ShowInstall);
        Assert.Equal("Install service", panel.InstallText);
        Assert.True(panel.ShowAcceptChangesOption);
        Assert.True(panel.AcceptChanges);

        // Install service -> saves run_mode = AlwaysOn, marks running, offers Restart HELM to connect.
        panel.InstallCommand.Execute(null);
        Assert.Single(manager.Calls, c => c == (CollectorInstallScope.System, CollectorServiceAction.Install, true));
        Assert.Equal(RunMode.AlwaysOn, session.Settings.Collection.RunMode);
        Assert.Equal("RUNNING", panel.StatusBadge);
        Assert.True(panel.IsBadgeAccent);
        Assert.False(panel.ShowInstall);
        Assert.True(panel.ShowStop);
        Assert.True(panel.ShowUninstall);
        Assert.True(panel.ShowRestartHelm);
        Assert.False(panel.ActionFailed);

        // Mark installed binary outdated -> shows Update service button; clicking updates it.
        manager.SystemOutdated = true;
        panel.Refresh();
        Assert.Equal("UPDATE AVAILABLE", panel.StatusBadge);
        Assert.True(panel.IsBadgeWarn);
        Assert.True(panel.ShowUpdate);
        Assert.Equal("Update service", panel.UpdateText);

        panel.UpdateCommand.Execute(null);
        Assert.Contains((CollectorInstallScope.System, CollectorServiceAction.Update, true), manager.Calls);
        Assert.Equal("RUNNING", panel.StatusBadge);
        Assert.False(panel.ShowUpdate);

        // Stop -> Start -> Uninstall.
        panel.StopCommand.Execute(null);
        Assert.Equal("STOPPED", panel.StatusBadge);
        Assert.True(panel.ShowStart);
        Assert.False(panel.ShowStop);

        panel.StartCommand.Execute(null);
        Assert.Equal("RUNNING", panel.StatusBadge);

        panel.UninstallCommand.Execute(null);
        Assert.Equal("NOT INSTALLED", panel.StatusBadge);
        Assert.True(panel.ShowInstall);
    }

    [Fact]
    public void Session_mode_manages_login_autostart_without_accept_changes_option()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        var manager = new FakeServiceManager();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "",
            manager, TestData.Inline);
        var panel = page.CollectorService;
        var runMode = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "collection.run_mode");

        runMode.Options[1].SelectCommand.Execute(null);
        Assert.Equal("LOGIN AUTOSTART", panel.Heading);
        Assert.False(panel.ShowAcceptChangesOption);
        Assert.True(panel.ShowInstall);
        Assert.Equal("Install autostart", panel.InstallText);

        panel.InstallCommand.Execute(null);
        Assert.Equal(RunMode.WithSession, session.Settings.Collection.RunMode);
        Assert.Equal("RUNNING", panel.StatusBadge);
        Assert.True(panel.ShowUninstall);
    }

    [Fact]
    public void With_ui_still_lets_user_stop_or_uninstall_an_existing_background_service()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        var manager = new FakeServiceManager { SystemInstalled = true, SystemRunning = true };
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "",
            manager, TestData.Inline);
        var panel = page.CollectorService;

        Assert.Equal("INSTALLED · RUNNING", panel.StatusBadge);
        Assert.True(panel.ShowStop);
        Assert.True(panel.ShowUninstall);
        Assert.False(panel.ShowInstall);

        panel.UninstallCommand.Execute(null);
        Assert.Equal("IN-PROCESS", panel.StatusBadge);
        Assert.False(panel.ShowUninstall);
    }

    [Fact]
    public void Cancelled_elevation_is_reported_calmly_without_error_styling()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        var manager = new FakeServiceManager
        {
            NextResult = new CollectorActionResult(false, "Administrator permission was cancelled.", Cancelled: true),
        };
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "",
            manager, TestData.Inline);
        var panel = page.CollectorService;
        var runMode = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "collection.run_mode");

        runMode.Options[2].SelectCommand.Execute(null);
        panel.InstallCommand.Execute(null);

        Assert.False(panel.ActionFailed);
        Assert.Equal("Administrator permission was cancelled.", panel.ActionMessage);
        Assert.Equal(RunMode.WithUi, session.Settings.Collection.RunMode);
    }

    [Fact]
    public void Installing_or_starting_service_hot_swaps_session_when_reconnect_callback_is_available()
    {
        using var session = new RecordingSession();
        var restart = new TestRestart();
        var manager = new FakeServiceManager();
        var reconnects = new List<(string? Message, CollectorInstallScope? Scope, bool ExpectRunning)>();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "",
            manager, TestData.Inline, reconnectSession: (msg, scope, running) => reconnects.Add((msg, scope, running)));
        var panel = page.CollectorService;
        var runMode = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "collection.run_mode");

        runMode.Options[2].SelectCommand.Execute(null);
        panel.InstallCommand.Execute(null);

        Assert.False(panel.ShowRestartHelm);
        var installCall = Assert.Single(reconnects);
        Assert.Equal(CollectorInstallScope.System, installCall.Scope);
        Assert.True(installCall.ExpectRunning);
        Assert.Contains("installed and started", installCall.Message, StringComparison.OrdinalIgnoreCase);

        // Starting a stopped service while still in-process also triggers hot-swap connect.
        reconnects.Clear();
        panel.StopCommand.Execute(null);
        Assert.Empty(reconnects); // not connected to service, so stopping does not need to switch session
        panel.StartCommand.Execute(null);
        var startCall = Assert.Single(reconnects);
        Assert.Equal(CollectorInstallScope.System, startCall.Scope);
        Assert.True(startCall.ExpectRunning);

        // If the service is already running while still in-process, Connect is offered directly.
        Assert.True(panel.ShowConnect);
        reconnects.Clear();
        panel.ConnectCommand.Execute(null);
        var connectCall = Assert.Single(reconnects);
        Assert.Equal(CollectorInstallScope.System, connectCall.Scope);
        Assert.True(connectCall.ExpectRunning);
    }

    [Fact]
    public void Stopping_or_uninstalling_connected_service_hot_swaps_back_to_in_process()
    {
        using var session = new RecordingSession
        {
            Collector = new CollectorInfo(CollectorKind.Remote, true, "service (pid 1234)"),
        };
        var restart = new TestRestart();
        var manager = new FakeServiceManager { SystemInstalled = true, SystemRunning = true };
        var reconnects = new List<(string? Message, CollectorInstallScope? Scope, bool ExpectRunning)>();
        using var page = new SettingsPageViewModel(session, TestData.Inline, restart.Restart, () => "",
            manager, TestData.Inline, reconnectSession: (msg, scope, running) => reconnects.Add((msg, scope, running)));
        var panel = page.CollectorService;
        var runMode = (ChoiceField)page.Draft.Fields.Single(f => f.Path == "collection.run_mode");

        runMode.Options[2].SelectCommand.Execute(null);
        panel.StopCommand.Execute(null);

        var stopCall = Assert.Single(reconnects);
        Assert.Equal(CollectorInstallScope.System, stopCall.Scope);
        Assert.False(stopCall.ExpectRunning);
        Assert.False(panel.ShowRestartHelm);

        reconnects.Clear();
        panel.UninstallCommand.Execute(null);
        var uninstallCall = Assert.Single(reconnects);
        Assert.Equal(CollectorInstallScope.System, uninstallCall.Scope);
        Assert.False(uninstallCall.ExpectRunning);
    }

    private sealed class FakeServiceManager : ICollectorServiceManager
    {
        public string? BundledExecutable => @"C:\apps\helm\helm-collector.exe";
        public bool SessionInstalled { get; set; }
        public bool SessionRunning { get; set; }
        public bool SessionOutdated { get; set; }
        public bool SystemInstalled { get; set; }
        public bool SystemRunning { get; set; }
        public bool SystemOutdated { get; set; }
        public bool SystemAcceptsChanges { get; set; }
        public CollectorActionResult? NextResult { get; set; }
        public List<(CollectorInstallScope Scope, CollectorServiceAction Action, bool AcceptChanges)> Calls { get; } = [];

        public CollectorInstallStatus GetStatus(CollectorInstallScope scope) => scope == CollectorInstallScope.Session
            ? new(scope, SessionInstalled, SessionRunning, SessionOutdated, true,
                SessionInstalled ? @"C:\Users\alice\AppData\Local\Programs\HELM\helm-collector.exe" : null,
                SessionInstalled ? (SessionRunning ? "Running" : "Stopped") : "Not installed.")
            : new(scope, SystemInstalled, SystemRunning, SystemOutdated, SystemAcceptsChanges,
                SystemInstalled ? @"C:\Program Files\HELM\helm-collector.exe" : null,
                SystemInstalled ? (SystemRunning ? "Running" : "Stopped") : "Not installed.");

        public CollectorActionResult Run(CollectorInstallScope scope, CollectorServiceAction action, bool acceptChanges = true)
        {
            Calls.Add((scope, action, acceptChanges));
            if (NextResult is { } custom)
            {
                NextResult = null;
                return custom;
            }

            if (scope == CollectorInstallScope.System)
            {
                switch (action)
                {
                    case CollectorServiceAction.Install:
                        SystemInstalled = true;
                        SystemRunning = true;
                        SystemOutdated = false;
                        SystemAcceptsChanges = acceptChanges;
                        return new(true, "System service installed and started.");
                    case CollectorServiceAction.Update:
                        SystemOutdated = false;
                        SystemRunning = true;
                        return new(true, "System service updated and restarted.");
                    case CollectorServiceAction.Start:
                        SystemRunning = true;
                        return new(true, "System service started.");
                    case CollectorServiceAction.Stop:
                        SystemRunning = false;
                        return new(true, "System service stopped.");
                    case CollectorServiceAction.Uninstall:
                        SystemInstalled = false;
                        SystemRunning = false;
                        SystemOutdated = false;
                        return new(true, "System service removed.");
                }
            }
            else
            {
                switch (action)
                {
                    case CollectorServiceAction.Install:
                        SessionInstalled = true;
                        SessionRunning = true;
                        SessionOutdated = false;
                        return new(true, "Login autostart installed and started.");
                    case CollectorServiceAction.Update:
                        SessionOutdated = false;
                        SessionRunning = true;
                        return new(true, "Login autostart updated and restarted.");
                    case CollectorServiceAction.Start:
                        SessionRunning = true;
                        return new(true, "Login autostart started.");
                    case CollectorServiceAction.Stop:
                        SessionRunning = false;
                        return new(true, "Login autostart stopped.");
                    case CollectorServiceAction.Uninstall:
                        SessionInstalled = false;
                        SessionRunning = false;
                        SessionOutdated = false;
                        return new(true, "Login autostart removed.");
                }
            }

            return new(false, "Unknown action.");
        }
    }
}
