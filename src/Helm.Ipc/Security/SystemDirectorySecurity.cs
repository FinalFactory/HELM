using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Helm.Ipc.Security;

/// <summary>
/// The system collector's state directory (Windows <c>%ProgramData%\HELM</c>: settings, history, incidents, log,
/// socket and lock file) must belong to the service before the service reads or writes anything in it. Any user may
/// create folders and files in <c>%ProgramData%</c>; a folder or settings file a user created first would otherwise
/// steer a collector that runs as SYSTEM.
/// </summary>
/// <remarks>
/// <para>
/// Windows: the folder gets a protected ACL: SYSTEM and Administrators full control, the service account (when it is
/// not SYSTEM, for example LocalService) modify, and authenticated users only the right to read the folder's
/// permissions and attributes (so clients can check the collector's identity) without inheritance, so no user can
/// read the history or open the lock file. A folder owned by another account gets a trusted owner, and every file
/// in it gets a trusted owner and the folder's inherited permissions. A folder that is a junction or symbolic link
/// is refused.
/// </para>
/// <para>Linux, macOS: the service manager creates these directories (systemd <c>StateDirectory=</c>, the launchd
/// install script) with mode 0750; nothing to do here.</para>
/// </remarks>
public static class SystemDirectorySecurity
{
    /// <summary>
    /// Creates or repairs <paramref name="directory"/> as described in the remarks. False, with the reason, when it
    /// is unsafe and cannot be repaired with this process's rights; the collector must not start then.
    /// </summary>
    public static bool TrySecure(string directory, out string? problem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        problem = null;
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            return TrySecureWindows(Path.GetFullPath(directory), out problem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or IdentityNotMappedException)
        {
            problem = $"{directory} cannot be secured: {ex.Message}";
            return false;
        }
    }

    /// <summary>The ACL described in the remarks, for the current process's account.</summary>
    [SupportedOSPlatform("windows")]
    internal static DirectorySecurity CreateAcl()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.LocalSystemSid), FileSystemRights.FullControl,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.BuiltinAdministratorsSid),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        if (ServiceAccount() is { } account)
        {
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Modify, inherit,
                PropagationFlags.None, AccessControlType.Allow));
        }

        // This folder only: enough to check the collector's identity (CollectorIdentity), nothing to read or write.
        security.AddAccessRule(new FileSystemAccessRule(Sid(WellKnownSidType.AuthenticatedUserSid),
            FileSystemRights.ReadPermissions | FileSystemRights.ReadAttributes | FileSystemRights.Traverse,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static bool TrySecureWindows(string directory, out string? problem)
    {
        var folder = new DirectoryInfo(directory);
        if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            problem = $"{directory} is a junction or symbolic link; remove it and start the collector again.";
            return false;
        }

        if (!folder.Exists)
        {
            folder.Create(CreateAcl());
            problem = null;
            return true;
        }

        var current = folder.GetAccessControl();
        var acl = CreateAcl();
        if (current.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrustedOwner(owner))
        {
            // Created by someone else first: the service takes it over (SYSTEM and administrators may set the owner).
            acl.SetOwner(TrustedOwner());
        }

        try
        {
            folder.SetAccessControl(acl);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            problem = $"{directory} is not owned by SYSTEM, Administrators or this service's account and cannot be " +
                $"taken over ({ex.Message}). Run packaging\\windows\\install-service.ps1 as administrator, or delete the folder.";
            return false;
        }

        // Files that were there before (perhaps created by another user) get a trusted owner and the folder's ACL.
        foreach (var file in folder.EnumerateFileSystemInfos())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 && file.Name != CollectorPaths.SocketFileName)
            {
                // A link planted in the folder could redirect the service's writes: removed (only the link).
                if (file is DirectoryInfo linkDirectory)
                {
                    linkDirectory.Delete();
                }
                else
                {
                    file.Delete();
                }

                continue;
            }

            Reset(file);
        }

        problem = null;
        return true;
    }

    /// <summary>Gives a file or folder a trusted owner and only the permissions it inherits.</summary>
    [SupportedOSPlatform("windows")]
    private static void Reset(FileSystemInfo item)
    {
        if (item is DirectoryInfo directory)
        {
            var security = new DirectorySecurity();
            security.SetOwner(OwnerFor(directory.GetAccessControl().GetOwner(typeof(SecurityIdentifier))));
            security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            directory.SetAccessControl(security);
            return;
        }

        var file = (FileInfo)item;
        var fileSecurity = new FileSecurity();
        fileSecurity.SetOwner(OwnerFor(file.GetAccessControl().GetOwner(typeof(SecurityIdentifier))));
        fileSecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        file.SetAccessControl(fileSecurity);
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier OwnerFor(IdentityReference? owner) =>
        owner is SecurityIdentifier sid && IsTrustedOwner(sid) ? sid : TrustedOwner();

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedOwner(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid == WindowsIdentity.GetCurrent().User;

    /// <summary>SYSTEM when the service runs as SYSTEM, otherwise Administrators (an elevated administrator may set it).</summary>
    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier TrustedOwner() =>
        WindowsIdentity.GetCurrent().User is { } user && user.IsWellKnown(WellKnownSidType.LocalSystemSid)
            ? user
            : Sid(WellKnownSidType.BuiltinAdministratorsSid);

    /// <summary>The account this process runs as when it is neither SYSTEM nor an administrator (LocalService), else null.</summary>
    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier? ServiceAccount()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        if (user is null || user.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            return null;
        }

        return user;
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier Sid(WellKnownSidType type) => new(type, null);
}
