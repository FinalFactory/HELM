using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Helm.Core.SystemInfo;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Byte layout of one glibc <c>struct utmp</c> record (bits/utmp.h) in <c>/run/utmp</c>. Measured with
/// <c>sizeof</c>/<c>offsetof</c> in glibc 2.41 containers (2026-10-11, gcc image, amd64 and arm64 under QEMU):
/// <list type="table">
/// <item><term>x86_64</term><description>384 bytes. <c>__WORDSIZE_TIME64_COMPAT32</c> is 1, so <c>ut_session</c>
/// and <c>ut_tv</c> are int32: session at 336, <c>tv_sec</c> at 340, <c>tv_usec</c> at 344.</description></item>
/// <item><term>aarch64</term><description>400 bytes. <c>__WORDSIZE_TIME64_COMPAT32</c> is 0: <c>long ut_session</c>
/// at 336, a 64-bit <c>struct timeval</c> at 344 (<c>tv_usec</c> at 352), padded to 8.</description></item>
/// </list>
/// Common to both: <c>short ut_type</c> at 0, <c>pid_t ut_pid</c> at 4, <c>ut_line[32]</c> at 8, <c>ut_id[4]</c> at
/// 40, <c>ut_user[32]</c> at 44, <c>ut_host[256]</c> at 76; little-endian. Other architectures are not supported
/// (no measured layout). The file is written by glibc programs (login, sshd, display managers); musl has no utmp.
/// </summary>
internal readonly record struct UtmpLayout(int RecordSize, int TimeOffset, bool Time64)
{
    public const int TypeOffset = 0;
    public const int PidOffset = 4;
    public const int LineOffset = 8;
    public const int LineSize = 32;
    public const int UserOffset = 44;
    public const int UserSize = 32;
    public const int HostOffset = 76;
    public const int HostSize = 256;

    /// <summary><c>USER_PROCESS</c>: a logged-in user.</summary>
    public const short UserProcess = 7;

    public static readonly UtmpLayout X64 = new(384, 340, Time64: false);
    public static readonly UtmpLayout Arm64 = new(400, 344, Time64: true);

    public static UtmpLayout? For(Architecture architecture) => architecture switch
    {
        Architecture.X64 => X64,
        Architecture.Arm64 => Arm64,
        _ => null,
    };
}

/// <summary>Parses utmp records into sessions.</summary>
internal static class UtmpParser
{
    /// <summary>
    /// The <c>USER_PROCESS</c> records of <paramref name="data"/>. Like <c>who</c>, a record whose process no longer
    /// exists (<paramref name="processExists"/> false; left behind by a crashed login) is skipped. A trailing partial
    /// record (the file being written) is ignored.
    /// </summary>
    public static List<UserSession> Parse(ReadOnlySpan<byte> data, UtmpLayout layout, Func<int, bool> processExists)
    {
        ArgumentNullException.ThrowIfNull(processExists);
        var sessions = new List<UserSession>();
        for (var offset = 0; offset + layout.RecordSize <= data.Length; offset += layout.RecordSize)
        {
            var record = data.Slice(offset, layout.RecordSize);
            if (BinaryPrimitives.ReadInt16LittleEndian(record[UtmpLayout.TypeOffset..]) != UtmpLayout.UserProcess)
            {
                continue;
            }

            var user = Text(record.Slice(UtmpLayout.UserOffset, UtmpLayout.UserSize));
            var pid = BinaryPrimitives.ReadInt32LittleEndian(record[UtmpLayout.PidOffset..]);
            if (user.Length == 0 || (pid > 0 && !processExists(pid)))
            {
                continue;
            }

            var line = Text(record.Slice(UtmpLayout.LineOffset, UtmpLayout.LineSize));
            var host = Text(record.Slice(UtmpLayout.HostOffset, UtmpLayout.HostSize));
            long seconds;
            long microseconds;
            if (layout.Time64)
            {
                seconds = BinaryPrimitives.ReadInt64LittleEndian(record[layout.TimeOffset..]);
                microseconds = BinaryPrimitives.ReadInt64LittleEndian(record[(layout.TimeOffset + 8)..]);
            }
            else
            {
                // glibc writes int32 seconds on x86_64 (Y2038-limited); read as unsigned to carry it to 2106.
                seconds = BinaryPrimitives.ReadUInt32LittleEndian(record[layout.TimeOffset..]);
                microseconds = BinaryPrimitives.ReadInt32LittleEndian(record[(layout.TimeOffset + 4)..]);
            }

            sessions.Add(new UserSession(user, host.Length == 0 ? null : host, LineNumber(line), "Active",
                line.Length == 0 ? null : line, LogonTime(seconds, microseconds)));
        }

        return sessions;
    }

    /// <summary>The trailing number of the line (<c>pts/3</c> → 3, <c>tty1</c> → 1, <c>:0</c> → 0), else null.</summary>
    internal static int? LineNumber(string line)
    {
        var start = line.Length;
        while (start > 0 && char.IsAsciiDigit(line[start - 1]))
        {
            start--;
        }

        return start < line.Length &&
            int.TryParse(line.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
    }

    private static DateTimeOffset? LogonTime(long seconds, long microseconds)
    {
        if (seconds <= 0 || seconds > 253402300799L || microseconds is < 0 or >= 1_000_000)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(microseconds * 10);
    }

    /// <summary>A fixed-size C field: up to the first NUL (none when it fills the field), UTF-8.</summary>
    private static string Text(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? field : field[..end]).Trim();
    }
}

/// <summary>
/// Logged-in users from <c>/run/utmp</c> (or <c>/var/run/utmp</c>). The file is world-readable, so no privileges are
/// needed. Systems that no longer write utmp (some distributions rely on systemd-logind only) give an empty list,
/// which registration reports as a diagnostic. utmp has no idle or lock state, so every session is "Active".
/// </summary>
internal sealed class UtmpUserSessions(LinuxSystemInfoOptions options, UtmpLayout layout) : IUserSessions
{
    /// <summary>Upper bound for the file (about 2700 records); a larger one is not a utmp file.</summary>
    private const int MaxFileBytes = 1 << 20;

    public IReadOnlyList<UserSession> GetSessions()
    {
        var path = FindFile(options);
        if (path is null)
        {
            return [];
        }

        byte[] data;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > MaxFileBytes)
            {
                return [];
            }

            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return UtmpParser.Parse(data, layout, pid =>
            Directory.Exists(Path.Combine(options.ProcRoot, pid.ToString(CultureInfo.InvariantCulture))));
    }

    /// <summary>The utmp file to read, or null when the system has none.</summary>
    internal static string? FindFile(LinuxSystemInfoOptions options)
    {
        var run = Path.Combine(options.RunRoot, "utmp");
        if (File.Exists(run))
        {
            return run;
        }

        var varRun = Path.Combine(options.VarRunRoot, "utmp");
        return File.Exists(varRun) ? varRun : null;
    }
}
