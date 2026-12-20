using Helm.Core.Diagnosis;
using Helm.Core.Processes;
using Helm.Core.SystemInfo;
using Helm.Ipc.Client;
using Helm.Ipc.Server;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Tests;

/// <summary>System lists, service control, incidents, alert severity, command lines and restarts over a real socket.</summary>
public sealed class ServerClientDiagnosisTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 11, 9, 0, 0, TimeSpan.Zero));
    private readonly TestSession _session;
    private readonly List<IDisposable> _owned = [];

    public ServerClientDiagnosisTests()
    {
        _session = new TestSession(_clock);
        _session.Provider.Set(TestProvider.Total, 12.5);
        _session.Run(1, TimeSpan.FromSeconds(1));
    }

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _session.Dispose();
        _dir.Dispose();
    }

    private string SocketPath => _dir.File("c.sock");

    private CollectorServer StartServer(bool acceptChanges = true, Action? restart = null)
    {
        var server = new CollectorServer(_session, new CollectorServerOptions
        {
            SocketPath = SocketPath,
            Role = "child",
            AcceptChanges = acceptChanges,
            RestartRequested = restart,
        });
        server.Start();
        _owned.Add(server);
        return server;
    }

    private RemoteSession Connect(bool reconnect = false)
    {
        var client = RemoteSession.Connect(new RemoteSessionOptions
        {
            SocketPath = SocketPath,
            Reconnect = reconnect,
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            TimeProvider = _clock,
            CallTimeout = TimeSpan.FromSeconds(5),
        });
        _owned.Add(client);
        return client;
    }

    [Fact]
    public void System_lists_and_service_control_go_through_the_collector()
    {
        _session.Services = [new ServiceInfo("sshd", "OpenSSH", null, ServiceState.Running, ServiceStartMode.Automatic, 812, "root", null)];
        _session.StartupItemList = [new StartupItem("Discord", "discord --min", "~/.config/autostart", StartupScope.User, true)];
        _session.ServiceControl = true;
        StartServer();
        IHelmSession client = Connect();

        Assert.Equal(_session.Services, client.GetServices());
        Assert.Equal(_session.StartupItemList, client.GetStartupItems());
        // The collector's platform cannot list users: null, not empty.
        Assert.Null(client.GetUserSessions());
        Assert.True(client.CanControlServices);
        Assert.True(client.TryControlService("sshd", start: false, out var failure));
        Assert.Null(failure);
        Assert.False(client.TryControlService("locked", start: true, out failure));
        Assert.Equal("Access is denied.", failure);
        Assert.Equal(["stop sshd", "start locked"], _session.ServiceCalls);
    }

    [Fact]
    public void A_system_collector_refuses_service_control_and_restarts()
    {
        _session.ServiceControl = true;
        var restarts = 0;
        StartServer(acceptChanges: false, restart: () => restarts++);
        IHelmSession client = Connect();

        Assert.False(client.CanControlServices);
        Assert.False(client.CanRestartCollector);
        Assert.False(client.TryControlService("sshd", true, out var failure));
        Assert.Contains("does not accept changes", failure, StringComparison.Ordinal);
        client.RestartCollector();
        Assert.Empty(_session.ServiceCalls);
        Assert.Equal(0, restarts);
    }

    [Fact]
    public void Incidents_are_mirrored_pushed_and_marked_through_the_collector()
    {
        var earlier = CodecExtensionTests.SampleIncident();
        _session.RecordIncident(earlier);
        StartServer();
        IHelmSession client = Connect();
        var recorded = new List<Incident>();
        client.IncidentRecorded += incident =>
        {
            lock (recorded)
            {
                recorded.Add(incident);
            }
        };

        // The list arrives with the initial state.
        Assert.Equal(earlier.Id, Assert.Single(client.Incidents).Id);

        var marked = client.MarkSlowNow();

        Assert.NotNull(marked);
        Assert.Equal(IncidentKind.UserMarked, marked.Kind);
        Assert.Equal("chrome", Assert.Single(marked.TopProcesses).Name);
        Wait.Until(() => client.Incidents.Count == 2, "the pushed list");
        Assert.Equal(marked.Id, client.Incidents[0].Id);
        Wait.Until(() =>
        {
            lock (recorded)
            {
                return recorded.Count == 1 && recorded[0].Id == marked.Id;
            }
        }, "IncidentRecorded once");
    }

    [Fact]
    public void Alert_severity_and_command_lines_reach_the_client()
    {
        StartServer();
        var client = Connect();
        _session.RaiseAlert(new AlertEvent("cpu", "CPU busy", TestProvider.Total, 97, _clock.GetUtcNow(), null,
            AlertSeverity.Critical));
        Wait.Until(() => client.Alerts.Count == 1, "the alert");
        Assert.Equal(AlertSeverity.Critical, client.Alerts[0].Severity);

        var subscribed = RemoteSession.Connect(new RemoteSessionOptions { SocketPath = SocketPath, SubscribeProcesses = true });
        _owned.Add(subscribed);
        _session.SetProcesses(new ProcessSnapshot(_clock.GetUtcNow(), ProcessFields.CpuTime,
            [new ProcessInfo(5, 1, 9, "app", "/opt/app", "me", "/opt/app", 1, 2, 3, 4, 5, 6, 7, "/opt/app --flag")]));
        Wait.Until(() => subscribed.Processes.Processes.Count == 1, "the process list");
        Assert.Equal("/opt/app --flag", subscribed.Processes.Processes[0].CommandLine);
    }

    [Fact]
    public void Restart_asks_the_collector_and_the_session_reconnects_to_the_new_one()
    {
        using var restarted = new ManualResetEventSlim();
        var server = StartServer(restart: restarted.Set);
        var client = Connect(reconnect: true);
        Assert.True(client.CanRestartCollector);
        Wait.Until(() => client.Latest.Get(TestProvider.Total).Raw == 12.5, "the first value");

        ((IHelmSession)client).RestartCollector();

        // The collector process would now stop its server, flush and exit; a new one starts on the same socket.
        Assert.True(restarted.Wait(TimeSpan.FromSeconds(5)), "the restart callback");
        server.Dispose();
        Wait.Until(() => !client.IsConnected, "the disconnect");
        Assert.False(client.CanRestartCollector);
        _session.Provider.Set(TestProvider.Total, 33);
        _session.Run(1, TimeSpan.FromSeconds(1));
        StartServer(restart: () => { });
        Wait.Until(() => client.IsConnected, "the reconnect");
        Wait.Until(() => client.Latest.Get(TestProvider.Total).Raw == 33, "values from the new collector");
        Assert.True(client.CanRestartCollector);
    }

    [Fact]
    public void A_collector_that_cannot_restart_says_so()
    {
        StartServer();
        var client = Connect();

        Assert.False(client.CanRestartCollector);
        ((IHelmSession)client).RestartCollector();
        // Refused with a reason; the collector keeps serving.
        Assert.True(client.IsConnected);
        Wait.Until(() => client.Latest.Get(TestProvider.Total).Raw == 12.5, "values");
    }
}
