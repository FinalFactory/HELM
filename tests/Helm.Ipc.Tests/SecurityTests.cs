using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Helm.Ipc.Security;
using Helm.Ipc.Server;

namespace Helm.Ipc.Tests;

/// <summary>Only the owner can reach a user collector's socket.</summary>
public sealed class SecurityTests
{
    [Fact]
    public void Unix_socket_is_owner_only_and_a_created_directory_is_private()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var socketPath = Path.Combine(dir.Path, "run", "c.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
        using var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socketPath });
        server.Start();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socketPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(socketPath)!));
    }

    [Fact]
    public void Unix_system_socket_is_open_to_the_group_only()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var socketPath = Path.Combine(dir.Path, "sys", "c.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
        using var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socketPath, SystemWide = true });
        server.Start();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite,
            File.GetUnixFileMode(socketPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
            UnixFileMode.GroupExecute, File.GetUnixFileMode(Path.GetDirectoryName(socketPath)!));
    }

    [Fact]
    public void Existing_user_directories_are_not_changed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
            UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(dir.Path, open);
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
        using var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = dir.File("c.sock") });
        server.Start();

        Assert.Equal(open, File.GetUnixFileMode(dir.Path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dir.File("c.sock")));
    }

    /// <summary>
    /// The per-user socket lives below <c>%LOCALAPPDATA%</c>; the socket file inherits that ACL: only the user, SYSTEM
    /// and Administrators, nobody else.
    /// </summary>
    [Fact]
    public void Windows_user_socket_inherits_an_owner_only_acl()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HELM-test-" +
            Guid.NewGuid().ToString("N")[..6]);
        try
        {
            var socketPath = Path.Combine(root, "c.sock");
            using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
            using (var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socketPath }))
            {
                server.Start();
                AssertOwnerOnly(socketPath);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// What the system socket's ACL relies on: Windows lets a client connect only with write access to the socket
    /// file, so read-only access to the directory and file keeps a client out.
    /// </summary>
    [Fact]
    public void Windows_connect_needs_write_access_to_the_socket_file()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var socketPath = dir.File("c.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
        using var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socketPath });
        server.Start();
        Assert.NotNull(CollectorProbe.TryGetWelcome(socketPath, TimeSpan.FromSeconds(2)));

        DenyWrite(socketPath);
        Assert.Null(CollectorProbe.TryGetWelcome(socketPath, TimeSpan.FromSeconds(2)));
    }

    [SupportedOSPlatform("windows")]
    private static void DenyWrite(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteData,
            AccessControlType.Deny));
        file.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOwnerOnly(string path)
    {
        var allowed = new HashSet<SecurityIdentifier>
        {
            WindowsIdentity.GetCurrent().User!,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        var rules = new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
        Assert.NotEmpty(rules);
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Allow)
            {
                Assert.Contains((SecurityIdentifier)rule.IdentityReference, allowed);
            }
        }
    }

    [Fact]
    public void A_second_collector_cannot_take_the_same_socket()
    {
        using var dir = new TempDirectory();
        var socketPath = dir.File("c.sock");
        using var first = InstanceLock.TryAcquire(socketPath, systemWide: false);
        Assert.NotNull(first);
        Assert.Null(InstanceLock.TryAcquire(socketPath, systemWide: false));
        first!.Dispose();
        using var again = InstanceLock.TryAcquire(socketPath, systemWide: false);
        Assert.NotNull(again);
    }

    [Fact]
    public void Socket_paths_must_be_absolute_and_short()
    {
        Assert.False(CollectorPaths.IsValidSocketPath("relative.sock", out _));
        Assert.False(CollectorPaths.IsValidSocketPath(Path.Combine(Path.GetTempPath(), new string('a', 120)), out var problem));
        Assert.Contains("longer", problem, StringComparison.Ordinal);
        Assert.True(CollectorPaths.IsValidSocketPath(CollectorPaths.UserSocket, out _), CollectorPaths.UserSocket);
        Assert.True(CollectorPaths.IsValidSocketPath(CollectorPaths.SystemSocket, out _));
    }

    [Fact]
    public void Peer_credentials_identify_the_current_process()
    {
        using var dir = new TempDirectory();
        var socketPath = dir.File("peer.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.Connect(new UnixDomainSocketEndPoint(socketPath));
        using var accepted = listener.Accept();

        var peer = PeerCredentials.TryGet(accepted, out var problem);
        Assert.True(peer is not null, problem ?? "peer is null");
        Assert.Null(problem);
        Assert.Equal(Environment.ProcessId, peer!.ProcessId);
        Assert.Equal(Environment.IsPrivilegedProcess, peer.IsAdministrator);
    }
}
