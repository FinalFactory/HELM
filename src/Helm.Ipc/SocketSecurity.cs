using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Helm.Ipc;

/// <summary>
/// Who may connect to the collector socket. A user collector is reachable by its own user only; the system service by
/// its group (Linux, macOS: <c>helm</c>, set by the service unit) or by authenticated users (Windows), who can read
/// but not change anything unless the service allows it (docs/collector.md).
/// </summary>
internal static partial class SocketSecurity
{
    /// <summary>Group whose members may use the system collector on Linux and macOS (created by the install script).</summary>
    public const string SystemGroup = "helm";

    private const UnixFileMode UserDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode GroupDirectory = UserDirectory | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
    private const UnixFileMode UserSocket = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode GroupSocket = UserSocket | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;

    /// <summary>
    /// Creates the socket's directory. A directory HELM creates, or one of the default HELM directories, is made
    /// private (0700, system 0750). A directory chosen by the user that already exists is left as it is: changing
    /// the mode of, say, <c>/tmp</c> would be wrong; the socket file itself is still restricted.
    /// </summary>
    public static void PrepareDirectory(string socketPath, bool systemWide)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(socketPath)) ??
            throw new ArgumentException("The socket path has no directory.", nameof(socketPath));
        var existed = Directory.Exists(directory);
        var isDefault = string.Equals(directory, Path.GetDirectoryName(CollectorPaths.UserSocket), PathComparison) ||
            string.Equals(directory, Path.GetDirectoryName(CollectorPaths.SystemSocket), PathComparison);

        if (OperatingSystem.IsWindows())
        {
            if (systemWide && (!existed || isDefault))
            {
                // Always enforced for the default folder, not only when it is new: a user may have created it first.
                if (!Security.SystemDirectorySecurity.TrySecure(directory, out var problem))
                {
                    throw new UnauthorizedAccessException(problem);
                }
            }
            else
            {
                // Per-user: below %LOCALAPPDATA%, whose inherited ACL grants only the user, SYSTEM and Administrators.
                Directory.CreateDirectory(directory);
            }

            return;
        }

        var mode = systemWide ? GroupDirectory : UserDirectory;
        Directory.CreateDirectory(directory, mode);
        if (!existed || isDefault)
        {
            File.SetUnixFileMode(directory, mode);
            if (systemWide)
            {
                SetSystemGroup(directory);
            }
        }
    }

    /// <summary>Restricts the socket file right after it was bound.</summary>
    public static void SecureSocketFile(string socketPath, bool systemWide)
    {
        if (OperatingSystem.IsWindows())
        {
            if (systemWide)
            {
                SecureSystemSocketWindows(socketPath);
            }

            return;
        }

        File.SetUnixFileMode(socketPath, systemWide ? GroupSocket : UserSocket);
        if (systemWide)
        {
            SetSystemGroup(socketPath);
        }
    }

    /// <summary>
    /// Gives a system path to the <see cref="SystemGroup"/> group when it exists. A new file on macOS takes its
    /// parent directory's group, not the process's, so the service's group setting alone is not enough. Without the
    /// group (or the right to change it) the path stays root's: only root can connect, which is safe.
    /// </summary>
    private static void SetSystemGroup(string path)
    {
        var group = GetGroupByName(SystemGroup);
        if (group == 0)
        {
            return;
        }

        // struct group { char* gr_name; char* gr_passwd; gid_t gr_gid; ... } on Linux and macOS.
        var gid = (uint)Marshal.ReadInt32(group, 2 * IntPtr.Size);
        _ = ChangeOwner(path, uint.MaxValue, gid);
    }

    [LibraryImport("libc", EntryPoint = "getgrnam", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetGroupByName(string name);

    [LibraryImport("libc", EntryPoint = "chown", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int ChangeOwner(string path, uint owner, uint group);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Connecting to an AF_UNIX socket on Windows needs write access to the socket file.</summary>
    [SupportedOSPlatform("windows")]
    private static void SecureSystemSocketWindows(string socketPath)
    {
        var file = new FileInfo(socketPath);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            FileSystemRights.ReadAndExecute | FileSystemRights.Write, AccessControlType.Allow));
        file.SetAccessControl(security);
    }
}

/// <summary>
/// Exclusive lock next to the socket, so two collectors never fight over one socket path. Held for the collector's
/// lifetime; the OS releases it when the process dies, so a crash never leaves a stale lock.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private InstanceLock(FileStream stream) => _stream = stream;

    /// <summary>
    /// Takes the lock for <paramref name="socketPath"/>, or returns null when another process holds it. Creates the
    /// socket directory with the permissions of <see cref="Server.CollectorServerOptions.SystemWide"/>.
    /// </summary>
    public static InstanceLock? TryAcquire(string socketPath, bool systemWide)
    {
        ArgumentNullException.ThrowIfNull(socketPath);
        SocketSecurity.PrepareDirectory(socketPath, systemWide);
        try
        {
            // FileShare.None is a share-mode lock on Windows and an exclusive flock on Unix.
            // Owner-only on Unix (0600), like the other state files.
            return new InstanceLock(new FileStream(socketPath + ".lock",
                Core.PrivateFiles.Options(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1)));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _stream.Dispose();
}
