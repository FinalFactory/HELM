using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Helm.Ipc.Security;
using Helm.Ipc.Server;

namespace Helm.Ipc.Tests;

/// <summary>
/// The system collector's folder (%ProgramData%\HELM) belongs to the service, whoever created it, before the service
/// writes anything there. Tested in temporary folders with the test process's rights.
/// </summary>
/// <remarks>Windows-only checks; on other systems every test returns at once (the service manager creates the folders).</remarks>
[SupportedOSPlatform("windows")]
public sealed class SystemDirectoryTests
{
    [Fact]
    public void A_new_system_folder_gets_a_protected_acl_without_user_access()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var folder = Path.Combine(dir.Path, "HELM");

        Assert.True(SystemDirectorySecurity.TrySecure(folder, out var problem), problem);

        AssertServiceOnly(folder);
    }

    [Fact]
    public void A_folder_created_first_with_user_write_access_is_repaired_with_the_files_in_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // As in %ProgramData%: Users may create files, CREATOR OWNER gets full control of what they create.
        using var dir = new TempDirectory();
        var folder = Path.Combine(dir.Path, "HELM");
        var open = new DirectorySecurity();
        open.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.BuiltinUsersSid),
            FileSystemRights.CreateFiles | FileSystemRights.AppendData | FileSystemRights.Write,
            InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        open.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.CreatorOwnerSid), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly,
            AccessControlType.Allow));
        open.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).Create(open);
        var settings = Path.Combine(folder, "settings.toml");
        File.WriteAllText(settings, "[history]\nmax_disk_megabytes = 500000\n");
        var fileSecurity = new FileInfo(settings).GetAccessControl();
        fileSecurity.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.BuiltinUsersSid), FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(settings).SetAccessControl(fileSecurity);

        Assert.True(SystemDirectorySecurity.TrySecure(folder, out var problem), problem);

        AssertServiceOnly(folder);
        var rules = new FileInfo(settings).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        Assert.All(rules, static r => Assert.True(r.IsInherited, $"explicit rule for {r.IdentityReference} kept"));
        Assert.DoesNotContain(rules, static r => ((SecurityIdentifier)r.IdentityReference).IsWellKnown(WellKnownSidType.BuiltinUsersSid));
    }

    [Fact]
    public void A_system_collector_socket_in_a_repaired_folder_is_reachable_and_trusted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDirectory();
        var folder = Path.Combine(dir.Path, "HELM");
        var socket = Path.Combine(folder, "collector.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
        using var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socket, SystemWide = true, Role = "service" });
        server.Start();

        AssertServiceOnly(folder);
        // Clients (authenticated users) may write the socket file to connect, and nothing else in the folder.
        var socketRules = new FileInfo(socket).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Where(static r => ((SecurityIdentifier)r.IdentityReference).IsWellKnown(WellKnownSidType.AuthenticatedUserSid))
            .ToList();
        Assert.Contains(socketRules, static r => (r.FileSystemRights & FileSystemRights.WriteData) != 0);
        // The folder is owned by this process's account here (no administrator rights in tests): trusted as the service.
        Assert.True(CollectorIdentity.VerifySocketFile(socket, CollectorScope.System).Trusted ||
            !Environment.IsPrivilegedProcess);
    }

    [SupportedOSPlatform("windows")]
    private static void AssertServiceOnly(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected, "the folder must not inherit %ProgramData%'s rules");
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            var sid = (SecurityIdentifier)rule.IdentityReference;
            Assert.False(sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid), "Users");
            Assert.False(sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid), "CREATOR OWNER");
            if (sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid))
            {
                Assert.Equal(InheritanceFlags.None, rule.InheritanceFlags);
                Assert.Equal(0, (int)(rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData |
                    FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions)));
            }
        }

        var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!;
        Assert.True(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            owner == WindowsIdentity.GetCurrent().User, $"owner {owner}");
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier Sid(WellKnownSidType type) => new(type, null);
}
