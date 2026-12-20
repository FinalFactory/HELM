using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Security;

/// <summary>Which kind of collector a client expects behind a socket.</summary>
public enum CollectorScope
{
    /// <summary>A collector of the current user ("with UI", "with session" or started by hand).</summary>
    User,

    /// <summary>The system service ("always on"), running as SYSTEM / LocalService / root.</summary>
    System,
}

/// <param name="Trusted">Whether the collector may be used.</param>
/// <param name="Reason">Why not (or what was checked), readable for the status bar and the log.</param>
public readonly record struct CollectorTrust(bool Trusted, string Reason);

/// <summary>
/// Checks that a socket belongs to the collector the app expects before the app trusts its data (and sends it
/// settings): the socket file is owned by the right account, its directory cannot be changed by other users, and the
/// collector's welcome reports the expected role. Another user could otherwise bind a socket in a folder they can
/// write and pose as the collector.
/// </summary>
/// <remarks>
/// <para>Windows: the socket file's owner must be the current user (user scope), SYSTEM, Administrators,
/// LocalService or NetworkService; no other account may write to, delete in or re-permission the directory, or
/// delete or re-permission the socket file.</para>
/// <para>Linux, macOS: the socket file and its directory must be owned by the current user (user scope) or root
/// (system scope; root is also accepted for user scope); the directory must not be group- or world-writable unless
/// it is sticky (<c>/tmp</c>), and a user socket must not be group- or world-accessible.</para>
/// </remarks>
public static class CollectorIdentity
{
    /// <summary>Roles a user collector reports in its welcome.</summary>
    public static IReadOnlyList<string> UserRoles { get; } = ["child", "session", "foreground"];

    /// <summary>Role the system service reports.</summary>
    public const string SystemRole = "service";

    /// <summary>The scope that fits a socket path: the system socket is <see cref="CollectorScope.System"/>.</summary>
    public static CollectorScope ScopeOf(string socketPath)
    {
        ArgumentNullException.ThrowIfNull(socketPath);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(Path.GetFullPath(socketPath), Path.GetFullPath(CollectorPaths.SystemSocket), comparison)
            ? CollectorScope.System
            : CollectorScope.User;
    }

    /// <summary>
    /// Checks the socket file and its directory (<see cref="VerifySocketFile"/>), then connects and checks the welcome
    /// (<see cref="VerifyWelcome"/>).
    /// </summary>
    public static CollectorTrust Verify(string socketPath, CollectorScope expected, TimeSpan timeout)
    {
        var file = VerifySocketFile(socketPath, expected);
        if (!file.Trusted)
        {
            return file;
        }

        return CollectorProbe.TryGetWelcome(socketPath, timeout, "helm identity check") is { } welcome
            ? VerifyWelcome(welcome, expected)
            : new CollectorTrust(false, $"no collector answers at {socketPath}");
    }

    /// <summary>Whether the welcome reports a role that fits <paramref name="expected"/>.</summary>
    public static CollectorTrust VerifyWelcome(WelcomeMessage welcome, CollectorScope expected)
    {
        ArgumentNullException.ThrowIfNull(welcome);
        var fits = expected == CollectorScope.System
            ? string.Equals(welcome.Role, SystemRole, StringComparison.Ordinal)
            : UserRoles.Contains(welcome.Role, StringComparer.Ordinal);
        return fits
            ? new CollectorTrust(true, $"{welcome.Role} collector (pid {welcome.ProcessId})")
            : new CollectorTrust(false, $"the collector reports role '{welcome.Role}', expected " +
                (expected == CollectorScope.System ? $"'{SystemRole}'" : string.Join(", ", UserRoles)));
    }

    /// <summary>Owner and permissions of the socket file and its directory (no connection is made).</summary>
    public static CollectorTrust VerifySocketFile(string socketPath, CollectorScope expected)
    {
        ArgumentNullException.ThrowIfNull(socketPath);
        if (!CollectorPaths.IsValidSocketPath(socketPath, out var problem))
        {
            return new CollectorTrust(false, problem!);
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(socketPath));
        if (directory is null)
        {
            return new CollectorTrust(false, "the socket path has no directory");
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return VerifyWindows(socketPath, directory, expected);
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return VerifyUnix(socketPath, directory, expected);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            PlatformNotSupportedException or IdentityNotMappedException)
        {
            return new CollectorTrust(false, $"the socket {socketPath} cannot be checked: {ex.Message}");
        }

        return new CollectorTrust(false, "the collector's identity cannot be checked on this platform");
    }

    // ---- Unix --------------------------------------------------------------------------------------------------

    [UnsupportedOSPlatform("windows")]
    private static CollectorTrust VerifyUnix(string socketPath, string directory, CollectorScope expected)
    {
        var self = UnixFileStatus.EffectiveUserId;
        if (!UnixFileStatus.TryGet(socketPath, out var file))
        {
            return new CollectorTrust(false, $"the socket {socketPath} does not exist or cannot be read");
        }

        if (!UnixFileStatus.TryGet(directory, out var folder))
        {
            return new CollectorTrust(false, $"the directory {directory} cannot be read");
        }

        if (file.FileType != UnixFileStatus.Socket)
        {
            return new CollectorTrust(false, $"{socketPath} is not a socket");
        }

        if (!TrustedUnixOwner(file.Uid, self, expected))
        {
            return new CollectorTrust(false, $"the socket {socketPath} belongs to uid {file.Uid}, expected " +
                ExpectedUnixOwner(self, expected));
        }

        if (!TrustedUnixOwner(folder.Uid, self, expected))
        {
            return new CollectorTrust(false, $"the directory {directory} belongs to uid {folder.Uid}, expected " +
                ExpectedUnixOwner(self, expected));
        }

        const UnixFileMode othersWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        if ((folder.Mode & othersWrite) != 0 && (folder.Mode & UnixFileMode.StickyBit) == 0)
        {
            return new CollectorTrust(false, $"other users can write to {directory}");
        }

        var forbidden = expected == CollectorScope.User
            ? UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite
            : UnixFileMode.OtherWrite;
        if ((file.Mode & forbidden) != 0)
        {
            return new CollectorTrust(false, $"the socket {socketPath} is open to other users");
        }

        return new CollectorTrust(true, $"socket owned by uid {file.Uid}");
    }

    private static bool TrustedUnixOwner(uint owner, uint self, CollectorScope expected) =>
        owner == 0 || (expected == CollectorScope.User && owner == self);

    private static string ExpectedUnixOwner(uint self, CollectorScope expected) =>
        expected == CollectorScope.User ? $"uid {self} or root" : "root";

    // ---- Windows -----------------------------------------------------------------------------------------------

    // FileSystemRights as plain masks (the enum members are marked Windows-only): WriteData/CreateFiles 0x2,
    // AppendData/CreateDirectories 0x4, DeleteSubdirectoriesAndFiles 0x40, Delete 0x10000, ChangePermissions 0x40000,
    // TakeOwnership 0x80000.
    private const int ChangeFolder = 0x2 | 0x4 | 0x40 | 0x10000 | 0x40000 | 0x80000;

    private const int ChangeSocket = 0x10000 | 0x40000 | 0x80000;

    // GENERIC_ALL and GENERIC_WRITE can appear unmapped in an ACE.
    private const int GenericChange = 0x10000000 | 0x40000000;

    [SupportedOSPlatform("windows")]
    private static CollectorTrust VerifyWindows(string socketPath, string directory, CollectorScope expected)
    {
        var self = WindowsIdentity.GetCurrent().User;
        var file = new FileInfo(socketPath);
        if (!file.Exists)
        {
            return new CollectorTrust(false, $"the socket {socketPath} does not exist");
        }

        var folder = new DirectoryInfo(directory);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new CollectorTrust(false, $"the directory {directory} is a link");
        }

        var fileSecurity = file.GetAccessControl();
        if (fileSecurity.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !TrustedWindowsAccount(owner, self, expected))
        {
            return new CollectorTrust(false, $"the socket {socketPath} belongs to " +
                $"{Describe(fileSecurity.GetOwner(typeof(SecurityIdentifier)))}, not to " +
                (expected == CollectorScope.User ? "the current user" : "SYSTEM or Administrators"));
        }

        if (FirstUntrusted(fileSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)), ChangeSocket, self,
                expected) is { } socketWriter)
        {
            return new CollectorTrust(false, $"{Describe(socketWriter)} may replace the socket {socketPath}");
        }

        var folderSecurity = folder.GetAccessControl();
        if (folderSecurity.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier folderOwner &&
            !TrustedWindowsAccount(folderOwner, self, expected))
        {
            return new CollectorTrust(false, $"the directory {directory} belongs to {Describe(folderOwner)}");
        }

        if (FirstUntrusted(folderSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)), ChangeFolder, self,
                expected) is { } folderWriter)
        {
            return new CollectorTrust(false, $"{Describe(folderWriter)} may write to {directory}");
        }

        return new CollectorTrust(true, $"socket owned by {Describe(owner)}");
    }

    /// <summary>The first account outside the trusted set that an allow rule gives one of <paramref name="rights"/>.</summary>
    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier? FirstUntrusted(AuthorizationRuleCollection rules, int rights,
        SecurityIdentifier? self, CollectorScope expected)
    {
        foreach (FileSystemAccessRule rule in rules)
        {
            // Inherit-only entries (CREATOR OWNER) do not apply to this object itself.
            if (rule.AccessControlType != AccessControlType.Allow ||
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                rule.IdentityReference is not SecurityIdentifier sid)
            {
                continue;
            }

            if (((int)rule.FileSystemRights & (rights | GenericChange)) != 0 &&
                !TrustedWindowsAccount(sid, self, expected))
            {
                return sid;
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static bool TrustedWindowsAccount(SecurityIdentifier sid, SecurityIdentifier? self, CollectorScope expected) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
        sid.IsWellKnown(WellKnownSidType.NetworkServiceSid) ||
        IsTrustedInstaller(sid) ||
        (expected == CollectorScope.User && self is not null && sid == self);

    // NT SERVICE\TrustedInstaller owns parts of the Windows directory tree.
    [SupportedOSPlatform("windows")]
    private static bool IsTrustedInstaller(SecurityIdentifier sid) =>
        sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    [SupportedOSPlatform("windows")]
    private static string Describe(IdentityReference? identity)
    {
        if (identity is null)
        {
            return "an unknown account";
        }

        try
        {
            return identity.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return identity.Value;
        }
    }
}
