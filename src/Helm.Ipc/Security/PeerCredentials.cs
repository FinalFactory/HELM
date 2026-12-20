using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Helm.Ipc.Security;

/// <summary>Who is on the other end of a connected Unix domain socket.</summary>
/// <param name="ProcessId">The peer's process id, or null when the OS does not say.</param>
/// <param name="UserId">Unix: the peer's effective user id; null on Windows.</param>
/// <param name="UserSid">Windows: the peer's user SID, or null when its token cannot be opened.</param>
/// <param name="IsAdministrator">
/// Windows: the peer's token is SYSTEM or an elevated member of Administrators (a filtered UAC token is not). Unix:
/// the peer is root.
/// </param>
internal sealed record PeerIdentity(int? ProcessId, uint? UserId, SecurityIdentifier? UserSid, bool IsAdministrator)
{
    public override string ToString() => UserSid is { } sid
        ? $"pid {ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "?"}, {sid}{(IsAdministrator ? ", administrator" : "")}"
        : $"pid {ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "?"}, uid {UserId?.ToString(CultureInfo.InvariantCulture) ?? "?"}";
}

/// <summary>
/// Peer credentials of an AF_UNIX connection: <c>SO_PEERCRED</c> on Linux, <c>LOCAL_PEERCRED</c>/<c>LOCAL_PEERPID</c>
/// on macOS, <c>SIO_AF_UNIX_GETPEERPID</c> plus the process token on Windows. The OS fills these in at connect time, so
/// a client cannot claim to be someone else.
/// </summary>
internal static partial class PeerCredentials
{
    // Linux <sys/socket.h>.
    private const int LinuxSolSocket = 1;
    private const int LinuxSoPeerCred = 17;

    // macOS <sys/un.h>.
    private const int MacSolLocal = 0;
    private const int MacLocalPeerCred = 1;
    private const int MacLocalPeerPid = 2;

    // Windows <afunix.h>: _WSAIOR(IOC_VENDOR, 256).
    private const int SioAfUnixGetPeerPid = 0x58000100;

    /// <summary>The peer of <paramref name="socket"/>, or null when the OS cannot tell (the reason is in <paramref name="problem"/>).</summary>
    public static PeerIdentity? TryGet(Socket socket, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(socket);
        problem = null;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
                Span<byte> credentials = stackalloc byte[12];
                if (socket.GetRawSocketOption(LinuxSolSocket, LinuxSoPeerCred, credentials) < 12)
                {
                    problem = "SO_PEERCRED returned too few bytes";
                    return null;
                }

                var pid = BitConverter.ToInt32(credentials);
                var uid = BitConverter.ToUInt32(credentials[4..]);
                return new PeerIdentity(pid, uid, null, uid == 0);
            }

            if (OperatingSystem.IsMacOS())
            {
                // struct xucred { u_int cr_version; uid_t cr_uid; short cr_ngroups; gid_t cr_groups[16]; }
                Span<byte> credentials = stackalloc byte[76];
                if (socket.GetRawSocketOption(MacSolLocal, MacLocalPeerCred, credentials) < 8)
                {
                    problem = "LOCAL_PEERCRED returned too few bytes";
                    return null;
                }

                var uid = BitConverter.ToUInt32(credentials[4..]);
                Span<byte> pidBytes = stackalloc byte[4];
                int? pid = socket.GetRawSocketOption(MacSolLocal, MacLocalPeerPid, pidBytes) >= 4
                    ? BitConverter.ToInt32(pidBytes)
                    : null;
                return new PeerIdentity(pid, uid, null, uid == 0);
            }

            if (OperatingSystem.IsWindows())
            {
                return TryGetWindows(socket, out problem);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or PlatformNotSupportedException)
        {
            problem = ex.Message;
            return null;
        }

        problem = "peer credentials are not available on this platform";
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static PeerIdentity? TryGetWindows(Socket socket, out string? problem)
    {
        // afunix.sys expects sizeof(ULONG) (4 bytes), and on some Windows builds returns 0 in lpcbBytesReturned
        // while still writing the peer PID into the output buffer (and accepts 8 bytes on 64-bit).
        var output = new byte[8];
        var returned = socket.IOControl(SioAfUnixGetPeerPid, null, output);
        var pid = BitConverter.ToInt32(output);
        if (pid <= 0)
        {
            problem = $"SIO_AF_UNIX_GETPEERPID returned {returned} bytes (pid {pid})";
            return null;
        }
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (process.IsInvalid)
        {
            problem = $"the peer process {pid} cannot be opened (error {Marshal.GetLastPInvokeError()})";
            return new PeerIdentity(pid, null, null, false);
        }

        if (!OpenProcessToken(process, TokenQuery | TokenDuplicate, out var rawToken))
        {
            problem = $"the token of the peer process {pid} cannot be opened (error {Marshal.GetLastPInvokeError()})";
            return new PeerIdentity(pid, null, null, false);
        }

        using (var token = new SafeAccessTokenHandle(rawToken))
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var sid = identity.User;
            var principal = new WindowsPrincipal(identity);
            var isAdministrator = sid?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true ||
                principal.IsInRole(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            problem = null;
            return new PeerIdentity(pid, null, sid, isAdministrator);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const uint TokenDuplicate = 0x0002;

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit,
        uint processId);

    [SupportedOSPlatform("windows")]
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out nint token);
}
