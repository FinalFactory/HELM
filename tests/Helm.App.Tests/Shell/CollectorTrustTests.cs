using Helm.App.DesignData;
using Helm.App.ViewModels;
using Helm.Ipc.Security;
using Helm.Ipc.Server;
using Helm.Runtime;

namespace Helm.App.Tests.Shell;

/// <summary>
/// The app checks who answers at a collector socket before it trusts the data (review finding: any user could bind
/// the system socket on Windows and pose as the service).
/// </summary>
public sealed class CollectorTrustTests : IDisposable
{
    // Windows: below %LOCALAPPDATA%, like the real per-user socket, whose inherited ACL grants only the user, SYSTEM
    // and Administrators (a temp folder may grant more, which the check rightly refuses).
    private readonly string _directory = Path.Combine(
        OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Path.GetTempPath(),
        "helm-trust-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _owned = [];

    public CollectorTrustTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private string Serve(string role)
    {
        var socket = Path.Combine(_directory, role + ".sock");
        var session = TestData.Session(new ManualTimeProvider(TestData.Start));
        var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socket, Role = role });
        server.Start();
        _owned.Add(session);
        _owned.Add(server);
        return socket;
    }

    [Fact]
    public void A_collector_of_this_user_at_a_user_socket_is_used()
    {
        var socket = Serve("session");

        using var session = AppSession.ConnectToRunning([(socket, CollectorScope.User)], TimeSpan.FromSeconds(20),
            out var refusal);

        Assert.True(session is not null, refusal);
        Assert.Null(refusal);
    }

    [Fact]
    public void A_user_owned_socket_posing_as_the_system_service_is_refused_with_a_reason()
    {
        // As root (CI containers) "this user" is the system owner, so the impersonation this test models cannot exist.
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess,
            "Running as root: a socket of this user is a system-owned socket.");
        // What another user can do on Windows: bind a socket in a folder they own and claim to be the service.
        var socket = Serve("service");

        using var session = AppSession.ConnectToRunning([(socket, CollectorScope.System)], TimeSpan.FromSeconds(20),
            out var refusal);

        Assert.Null(session);
        Assert.NotNull(refusal);
        Assert.StartsWith(MainViewModel.UntrustedCollectorNote + " at " + socket + ": ", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void A_collector_with_the_wrong_role_is_refused()
    {
        var socket = Serve("service"); // the system service's role at a user socket

        using var session = AppSession.ConnectToRunning([(socket, CollectorScope.User)], TimeSpan.FromSeconds(20),
            out var refusal);

        Assert.Null(session);
        Assert.Contains("role 'service'", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_socket_is_skipped_without_a_refusal_and_the_next_one_is_used()
    {
        var socket = Serve("child");

        using var session = AppSession.ConnectToRunning(
            [(Path.Combine(_directory, "nobody.sock"), CollectorScope.System), (socket, CollectorScope.User)],
            TimeSpan.FromSeconds(20), out var refusal);

        Assert.True(session is not null, refusal);
        Assert.Null(refusal);
    }

    [Fact]
    public void The_status_bar_names_a_refused_collector_in_the_warning_colour()
    {
        using var session = new RecordingSession();
        using var shell = new MainViewModel(session, TestData.Inline,
            collectorNote: MainViewModel.UntrustedCollectorNote + @" at C:\ProgramData\HELM\collector.sock: owner is X");

        Assert.Equal("collector: in-process · not elevated · " + MainViewModel.UntrustedCollectorNote, shell.CollectorText);
        Assert.True(shell.HasCollectorNote);
        Assert.Contains("owner is X", shell.CollectorTip, StringComparison.Ordinal);
        Assert.Equal(CollectorKind.InProcess, session.Collector.Kind);
    }
}
