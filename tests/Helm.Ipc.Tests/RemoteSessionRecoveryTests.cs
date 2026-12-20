using System.Net.Sockets;
using Helm.Core.Sensors;
using Helm.Ipc.Client;
using Helm.Ipc.Protocol;
using Helm.Ipc.Security;
using Helm.Ipc.Server;
using Helm.Ipc.Transport;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Tests;

/// <summary>A remote session across collector restarts and lost connections, and what it reports meanwhile.</summary>
public sealed class RemoteSessionRecoveryTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly TestSession _session;
    private readonly List<IDisposable> _owned = [];

    public RemoteSessionRecoveryTests()
    {
        _session = new TestSession(_clock);
        _session.Provider.Set(TestProvider.Total, 12.5);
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

    private RemoteSession Connect(bool reconnect = false, CollectorScope? scope = null)
    {
        var client = RemoteSession.Connect(new RemoteSessionOptions
        {
            SocketPath = SocketPath,
            Reconnect = reconnect,
            ReconnectDelay = TimeSpan.FromMilliseconds(100),
            TimeProvider = _clock,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            CallTimeout = TimeSpan.FromSeconds(5),
            ExpectedScope = scope,
        });
        _owned.Add(client);
        return client;
    }

    [Fact]
    public async Task The_session_reconnects_after_a_connection_that_drops_right_after_its_handshake()
    {
        var server = StartServer();
        var client = Connect(reconnect: true);
        Assert.True(client.IsConnected);

        // The collector goes away; a short-lived one answers the reconnect once and closes right after its state.
        server.Dispose();
        Wait.Until(() => !client.IsConnected, "disconnect");
        using (var fake = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            if (File.Exists(SocketPath))
            {
                File.Delete(SocketPath);
            }

            fake.Bind(new UnixDomainSocketEndPoint(SocketPath));
            fake.Listen(4);
            using var accepted = fake.Accept();
            var reader = new FrameReader(accepted, IpcProtocol.MaxClientMessageBytes);
            var hello = await reader.ReadAsync(CancellationToken.None);
            var w = new MessageWriter();
            w.Start(MessageType.Welcome, hello.CorrelationId);
            MessageCodec.Write(w, new WelcomeMessage(1, false, "child", 1, "testos", null, [.. TestSession.Tiers], false, true));
            accepted.Send(w.AsMemory().Span);
            w.Start(MessageType.Modules);
            MessageCodec.Write(w, (IReadOnlyList<ModuleState>)[]);
            accepted.Send(w.AsMemory().Span);
            w.Start(MessageType.Settings);
            MessageCodec.WriteSettings(w, SettingsStore.Format(new HelmSettings()));
            accepted.Send(w.AsMemory().Span);
            w.Start(MessageType.Incidents);
            MessageCodec.Write(w, new IncidentsMessage(null, []));
            accepted.Send(w.AsMemory().Span);
            w.Start(MessageType.Alerts);
            MessageCodec.Write(w, new AlertsMessage(null, []));
            accepted.Send(w.AsMemory().Span);
            accepted.Shutdown(SocketShutdown.Both);
        }

        File.Delete(SocketPath);
        await Task.Delay(300);

        // The real collector is back: the session must find it.
        StartServer();
        Wait.Until(() => client.IsConnected, "reconnect after the short-lived collector", TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Statuses_and_resource_usage_of_a_collector_that_is_gone_are_not_shown()
    {
        var server = StartServer();
        _session.Tick();
        var client = Connect(reconnect: true);
        Assert.Equal(0.05, client.GetResourceUsage().CpuPercentOfOneCore);
        Assert.NotEmpty(client.GetProviderStatuses());
        Assert.Contains("test: no temperatures", client.Diagnostics);

        server.Dispose();
        Wait.Until(() => !client.IsConnected, "disconnect");

        Assert.True(double.IsNaN(client.GetResourceUsage().CpuPercentOfOneCore));
        Assert.Equal(0UL, client.GetResourceUsage().PrivateBytes);
        Assert.Empty(client.GetProviderStatuses());
        Assert.DoesNotContain("test: no temperatures", client.Diagnostics);
        Assert.Contains(client.Diagnostics, static d => d.StartsWith("Collector disconnected", StringComparison.Ordinal));
    }

    [Fact]
    public void Modules_show_the_applied_states_when_ApplyModules_returns()
    {
        StartServer();
        var client = Connect();
        // No push follows the change: only the session's own answer can update Modules.
        _session.RaiseSettingsChangedOnApply = false;

        client.ApplyModules(new Dictionary<string, bool> { ["nvml"] = true });

        Assert.True(client.Modules.Single(static m => m.Info.Id == "nvml").Enabled);
    }

    [Fact]
    public void A_service_manager_failure_reaches_the_app_with_its_message()
    {
        StartServer();
        var client = Connect();
        _session.Services = null;
        _session.ServicesUnavailableReason = "The RPC server is unavailable.";

        Assert.Null(client.GetServices());
        Assert.Equal("The RPC server is unavailable.", client.ServicesUnavailableReason);

        _session.ServicesUnavailableReason = null;
        _session.Services = [];
        Assert.NotNull(client.GetServices());
        Assert.Null(client.ServicesUnavailableReason);
    }

    [Fact]
    public void A_restart_refusal_comes_back_with_the_collectors_reason()
    {
        StartServer(acceptChanges: false, restart: static () => { });
        var client = Connect();

        Assert.False(client.TryRestartCollector(out var failure));
        Assert.Contains("does not accept changes", failure, StringComparison.Ordinal);
        Assert.False(((IHelmSession)client).TryRestartCollector(out _));
    }

    [Fact]
    public void A_restart_that_the_collector_accepts_reports_success()
    {
        using var restarted = new ManualResetEventSlim();
        StartServer(restart: restarted.Set);
        var client = Connect();

        Assert.True(client.TryRestartCollector(out var failure));
        Assert.Null(failure);
        Assert.True(restarted.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void A_session_that_expects_the_system_service_refuses_a_user_collector()
    {
        StartServer();

        var refused = RemoteSession.TryConnect(new RemoteSessionOptions
        {
            SocketPath = SocketPath,
            ExpectedScope = CollectorScope.System,
            TimeProvider = _clock,
        }, out var error);

        Assert.Null(refused);
        Assert.StartsWith("collector not trusted:", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_that_expects_a_user_collector_accepts_one_in_a_private_directory()
    {
        // %TEMP% may carry extra entries (sandboxes, other tools); the collector's real home has only the user.
        MakePrivate(_dir.Path);
        StartServer();

        var client = Connect(scope: CollectorScope.User);

        Assert.True(client.IsConnected);
        Assert.True(CollectorIdentity.Verify(SocketPath, CollectorScope.User, TimeSpan.FromSeconds(2)).Trusted);
        var asSystem = CollectorIdentity.Verify(SocketPath, CollectorScope.System, TimeSpan.FromSeconds(2));
        Assert.False(asSystem.Trusted);
        Assert.NotEmpty(asSystem.Reason);
    }

    [Fact]
    public void A_socket_in_a_directory_other_users_can_write_is_not_trusted()
    {
        MakePrivate(_dir.Path);
        StartServer();
        Assert.True(CollectorIdentity.VerifySocketFile(SocketPath, CollectorScope.User).Trusted);

        if (OperatingSystem.IsWindows())
        {
            var directory = new DirectoryInfo(_dir.Path);
            var security = directory.GetAccessControl();
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Allow));
            directory.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(_dir.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }

        var trust = CollectorIdentity.VerifySocketFile(SocketPath, CollectorScope.User);
        Assert.False(trust.Trusted);
        Assert.Contains("write to", trust.Reason, StringComparison.Ordinal);
    }

    /// <summary>Only the current user, SYSTEM and Administrators (Windows), or 0700 (Unix).</summary>
    private static void MakePrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const System.Security.AccessControl.InheritanceFlags inherit =
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            foreach (var sid in new[]
                     {
                         System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                         new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
                         new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null),
                     })
            {
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(sid,
                    System.Security.AccessControl.FileSystemRights.FullControl, inherit,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            }

            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
