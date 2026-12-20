using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.SystemInfo;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.SystemInfo;

/// <summary>
/// Logged-on users from Remote Desktop Services (WTSEnumerateSessionsW), which also covers the console session and
/// fast user switching. Sessions without a user (session 0, the RDP listener, a login screen) are skipped. Querying
/// sessions of the local server needs no elevation.
/// </summary>
/// <remarks>Stateless and thread-safe.</remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsUserSessions : IUserSessions
{
    /// <exception cref="Win32Exception">Sessions cannot be enumerated (Remote Desktop Services not running).</exception>
    public IReadOnlyList<UserSession> GetSessions()
    {
        WtsSessionInfo* sessions = null;
        uint count = 0;
        if (!WTSEnumerateSessions(WtsCurrentServerHandle, 0, 1, &sessions, &count))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var result = new List<UserSession>((int)count);
            for (var i = 0; i < count; i++)
            {
                var session = sessions[i];
                var userName = QueryString(session.SessionId, WtsInfoClassUserName);
                if (userName is null)
                {
                    continue;
                }

                var winStation = session.WinStationName == 0
                    ? null
                    : NullIfEmpty(new string((char*)session.WinStationName));
                var terminal = QueryString(session.SessionId, WtsInfoClassClientName) ?? winStation;
                result.Add(new UserSession(userName, QueryString(session.SessionId, WtsInfoClassDomainName),
                    (int)session.SessionId, StateName(session.State), terminal, QueryLogonTime(session.SessionId)));
            }

            return result;
        }
        finally
        {
            WTSFreeMemory(sessions);
        }
    }

    /// <summary>WTS_CONNECTSTATE_CLASS as Windows names it in Task Manager and <c>query session</c>.</summary>
    internal static string StateName(int state) => state switch
    {
        0 => "Active",
        1 => "Connected",
        2 => "Connecting",
        3 => "Shadowing",
        4 => "Disconnected",
        5 => "Idle",
        6 => "Listening",
        7 => "Resetting",
        8 => "Down",
        9 => "Initializing",
        _ => "Unknown",
    };

    /// <summary>FILETIME (UTC) to a time; 0 or negative means the session did not report it.</summary>
    internal static DateTimeOffset? ToTime(long fileTime) =>
        fileTime <= 0 ? null : new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime), TimeSpan.Zero);

    /// <summary>The user logged on to a session (without the domain, as Task Manager shows it); null when nobody is.</summary>
    internal static string? UserNameOf(uint sessionId) => QueryString(sessionId, WtsInfoClassUserName);

    private static string? QueryString(uint sessionId, int infoClass)
    {
        void* buffer = null;
        uint bytes = 0;
        if (!WTSQuerySessionInformation(WtsCurrentServerHandle, sessionId, infoClass, &buffer, &bytes))
        {
            return null;
        }

        try
        {
            return buffer == null ? null : NullIfEmpty(new string((char*)buffer));
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static DateTimeOffset? QueryLogonTime(uint sessionId)
    {
        void* buffer = null;
        uint bytes = 0;
        if (!WTSQuerySessionInformation(WtsCurrentServerHandle, sessionId, WtsInfoClassSessionInfo, &buffer, &bytes))
        {
            return null;
        }

        try
        {
            return buffer == null || bytes < sizeof(WtsInfo) ? null : ToTime(((WtsInfo*)buffer)->LogonTime);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static string? NullIfEmpty(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
