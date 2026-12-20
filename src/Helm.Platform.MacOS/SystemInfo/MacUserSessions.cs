using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Helm.Core.SystemInfo;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.SystemInfo;

/// <summary>
/// <c>struct utmpx</c> from Libc <c>include/utmpx.h</c> (apple-oss-distributions/Libc, same on x86_64 and arm64):
/// <c>ut_user[256]</c> at 0 (<c>_UTX_USERSIZE</c>), <c>ut_id[4]</c> at 256, <c>ut_line[32]</c> at 260,
/// <c>pid_t ut_pid</c> at 292, <c>short ut_type</c> at 296, <c>struct timeval ut_tv</c> at 304 (aligned to 8),
/// <c>ut_host[256]</c> at 320, <c>__uint32_t ut_pad[16]</c> at 576; 640 bytes. Pinned by a layout test.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Utmpx
{
    public const int UserSize = 256;
    public const int IdSize = 4;
    public const int LineSize = 32;
    public const int HostSize = 256;

    /// <summary><c>USER_PROCESS</c> (utmpx.h).</summary>
    public const short UserProcess = 7;

    public fixed byte User[UserSize];
    public fixed byte Id[IdSize];
    public fixed byte Line[LineSize];
    public int Pid;
    public short Type;
    public Timeval Time;
    public fixed byte Host[HostSize];
    public fixed uint Pad[16];
}

/// <summary>The libSystem utmpx calls. They share one static cursor and buffer: callers serialize.</summary>
internal static unsafe partial class UtmpxNative
{
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "setutxent")]
    public static partial void SetUtxEnt();

    /// <summary>The next record, or null at the end. Points into libc's static buffer until the next call.</summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "getutxent")]
    public static partial Utmpx* GetUtxEnt();

    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "endutxent")]
    public static partial void EndUtxEnt();
}

/// <summary>Turns utmpx records into sessions; pure, so it is tested with hand-made records on any OS.</summary>
internal static class UtmpxConverter
{
    /// <summary>A session for a <c>USER_PROCESS</c> record with a user name, else null.</summary>
    public static unsafe UserSession? ToSession(in Utmpx record)
    {
        if (record.Type != Utmpx.UserProcess)
        {
            return null;
        }

        fixed (Utmpx* r = &record)
        {
            var user = Text(new ReadOnlySpan<byte>(r->User, Utmpx.UserSize));
            if (user.Length == 0)
            {
                return null;
            }

            var line = Text(new ReadOnlySpan<byte>(r->Line, Utmpx.LineSize));
            var host = Text(new ReadOnlySpan<byte>(r->Host, Utmpx.HostSize));
            DateTimeOffset? logon = null;
            if (r->Time.Seconds is > 0 and <= 253402300799L && r->Time.Microseconds is >= 0 and < 1_000_000)
            {
                logon = DateTimeOffset.FromUnixTimeSeconds(r->Time.Seconds).AddTicks(r->Time.Microseconds * 10L);
            }

            return new UserSession(user, host.Length == 0 ? null : host, LineNumber(line), "Active",
                line.Length == 0 ? null : line, logon);
        }
    }

    /// <summary>Trailing number of the line (<c>ttys003</c> → 3, <c>console</c> → null).</summary>
    internal static int? LineNumber(string line)
    {
        var start = line.Length;
        while (start > 0 && char.IsAsciiDigit(line[start - 1]))
        {
            start--;
        }

        return start < line.Length && int.TryParse(line.AsSpan(start), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static string Text(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? field : field[..end]).Trim();
    }
}

/// <summary>
/// Logged-in users from the utmpx database (<c>getutxent</c>, no privileges needed). utmpx has no idle or lock
/// state, so every session is "Active". Compiles; untested on macOS (no Mac available).
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacUserSessions : IUserSessions
{
    /// <summary>getutxent uses process-wide state: one reader at a time, also across instances.</summary>
    private static readonly Lock Gate = new();

    public unsafe IReadOnlyList<UserSession> GetSessions()
    {
        var sessions = new List<UserSession>();
        lock (Gate)
        {
            UtmpxNative.SetUtxEnt();
            try
            {
                for (var record = UtmpxNative.GetUtxEnt(); record != null; record = UtmpxNative.GetUtxEnt())
                {
                    if (UtmpxConverter.ToSession(in *record) is { } session)
                    {
                        sessions.Add(session);
                    }
                }
            }
            finally
            {
                UtmpxNative.EndUtxEnt();
            }
        }

        return sessions;
    }
}
