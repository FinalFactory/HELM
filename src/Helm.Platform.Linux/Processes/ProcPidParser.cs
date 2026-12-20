using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Processes;

/// <summary>The fields of <c>/proc/&lt;pid&gt;/stat</c> HELM uses (proc_pid_stat(5); fields numbered from 1).</summary>
internal struct PidStat
{
    /// <summary>Field 1.</summary>
    public int ProcessId;

    /// <summary>Field 3: R, S, D, Z, T, t, X, I, …</summary>
    public byte State;

    /// <summary>Field 4; 0 for the init process and for kthreadd.</summary>
    public int ParentProcessId;

    /// <summary>Field 6: session id (the pid of the session leader, 0 for kernel threads).</summary>
    public int SessionId;

    /// <summary>Field 10: minor faults (no disk read needed).</summary>
    public ulong MinorFaults;

    /// <summary>Field 12: major faults (page read from disk).</summary>
    public ulong MajorFaults;

    /// <summary>Field 14, in clock ticks (<c>sysconf(_SC_CLK_TCK)</c>).</summary>
    public ulong UserTicks;

    /// <summary>Field 15, in clock ticks.</summary>
    public ulong SystemTicks;

    /// <summary>Field 19: nice value, -20 to 19.</summary>
    public int Nice;

    /// <summary>Field 20.</summary>
    public int ThreadCount;

    /// <summary>Field 22: start time in clock ticks after boot.</summary>
    public ulong StartTicks;

    /// <summary>Field 23: virtual memory size in bytes.</summary>
    public ulong VirtualBytes;

    /// <summary>Field 24: resident set in pages.</summary>
    public ulong ResidentPages;

    /// <summary>
    /// Stopped by a signal or a debugger: <c>T</c> (stopped) and <c>t</c> (tracing stop). Task Manager's
    /// "Suspended".
    /// </summary>
    public readonly bool IsStopped => State is (byte)'T' or (byte)'t';

    /// <summary>Exited, not yet reaped by its parent (<c>Z</c>).</summary>
    public readonly bool IsZombie => State == (byte)'Z';
}

/// <summary>The counters of <c>/proc/&lt;pid&gt;/io</c> HELM uses.</summary>
internal struct PidIo
{
    /// <summary><c>read_bytes</c>: bytes fetched from the storage layer.</summary>
    public ulong ReadBytes;

    /// <summary><c>write_bytes</c>: bytes sent to the storage layer.</summary>
    public ulong WriteBytes;

    /// <summary><c>syscr</c>: read-like system calls (read, pread, readv, … on any file, socket or pipe).</summary>
    public ulong ReadCalls;

    /// <summary><c>syscw</c>: write-like system calls.</summary>
    public ulong WriteCalls;

    /// <summary>Both <c>syscr</c> and <c>syscw</c> were present and valid.</summary>
    public bool HasCalls;
}

/// <summary>
/// Allocation-free parsing of the per-process procfs files. Pure functions over bytes, so they are tested against
/// captured and hand-made content on any OS.
/// </summary>
internal static class ProcPidParser
{
    /// <summary>
    /// Parses <c>/proc/&lt;pid&gt;/stat</c>. The command name (field 2) is in parentheses and may itself contain spaces
    /// and parentheses (<c>my (weird) proc</c>, or even <c>a) S 1 (b</c>): the kernel does not escape it. The kernel
    /// writes nothing after it but numbers and the one-letter state, so the fields after it start after the LAST
    /// <c>')'</c>.
    /// </summary>
    public static bool TryParseStat(ReadOnlySpan<byte> content, out PidStat stat)
    {
        stat = default;
        var open = content.IndexOf((byte)'(');
        var close = content.LastIndexOf((byte)')');
        if (open <= 0 || close < open ||
            !Ascii.TryParseInt64(Ascii.Trim(content[..open]), out var pid) || pid is <= 0 or > int.MaxValue)
        {
            return false;
        }

        // Token i after the name is field i + 3.
        var tokens = new TokenReader(content[(close + 1)..]);
        if (!tokens.TryNext(out var state) || state.Length != 1 ||
            !TryNextInt32(ref tokens, out var ppid) ||
            !tokens.Skip(1) || // field 5: pgrp
            !TryNextInt32(ref tokens, out var session) ||
            !tokens.Skip(3) || // fields 7-9: tty_nr, tpgid, flags
            !tokens.TryNextUInt64(out var minorFaults) ||
            !tokens.Skip(1) || // field 11: cminflt
            !tokens.TryNextUInt64(out var majorFaults) ||
            !tokens.Skip(1) || // field 13: cmajflt
            !tokens.TryNextUInt64(out var utime) ||
            !tokens.TryNextUInt64(out var stime) ||
            !tokens.Skip(3) || // fields 16-18: cutime, cstime, priority
            !TryNextInt32(ref tokens, out var nice) ||
            !TryNextInt32(ref tokens, out var threads) ||
            !tokens.Skip(1) || // field 21: itrealvalue
            !tokens.TryNextUInt64(out var start) ||
            !tokens.TryNextUInt64(out var vsize) ||
            !TryNextInt64(ref tokens, out var rss))
        {
            return false;
        }

        stat.ProcessId = (int)pid;
        stat.State = state[0];
        stat.ParentProcessId = ppid;
        stat.SessionId = session;
        stat.MinorFaults = minorFaults;
        stat.MajorFaults = majorFaults;
        stat.VirtualBytes = vsize;
        stat.UserTicks = utime;
        stat.SystemTicks = stime;
        stat.Nice = nice;
        stat.ThreadCount = threads;
        stat.StartTicks = start;
        // rss is a signed long in the kernel; it is never negative in practice, but a bogus value must not wrap.
        stat.ResidentPages = rss > 0 ? (ulong)rss : 0;
        return true;
    }

    /// <summary>The raw command name (field 2) of a stat line, or empty if the line is malformed.</summary>
    public static ReadOnlySpan<byte> CommandName(ReadOnlySpan<byte> content)
    {
        var open = content.IndexOf((byte)'(');
        var close = content.LastIndexOf((byte)')');
        return open < 0 || close <= open ? default : content[(open + 1)..close];
    }

    /// <summary>
    /// Parses <c>/proc/&lt;pid&gt;/statm</c>: <c>size resident shared text lib data dt</c>, in pages.
    /// <c>shared</c> is RssFile + RssShmem, so <c>resident - shared</c> is RssAnon.
    /// </summary>
    public static bool TryParseStatm(ReadOnlySpan<byte> content, out ulong residentPages, out ulong sharedPages)
    {
        residentPages = 0;
        sharedPages = 0;
        var tokens = new TokenReader(content);
        return tokens.Skip(1) && tokens.TryNextUInt64(out residentPages) && tokens.TryNextUInt64(out sharedPages);
    }

    /// <summary>
    /// Reads <c>read_bytes</c> and <c>write_bytes</c> of <c>/proc/&lt;pid&gt;/io</c>: bytes the process caused to be
    /// fetched from or sent to the storage layer (page cache hits and pipes/sockets excluded, unlike rchar/wchar).
    /// </summary>
    /// <returns>False if either line is missing (kernel without task I/O accounting) or malformed.</returns>
    public static bool TryParseIo(ReadOnlySpan<byte> content, out ulong readBytes, out ulong writeBytes)
    {
        var ok = TryParseIo(content, out PidIo io);
        readBytes = io.ReadBytes;
        writeBytes = io.WriteBytes;
        return ok;
    }

    /// <summary>
    /// Reads <c>read_bytes</c>, <c>write_bytes</c> and the system call counts <c>syscr</c>/<c>syscw</c> (Task
    /// Manager's "I/O reads"/"I/O writes": operations, not bytes; on Linux they count every read-like and write-like
    /// call, also on sockets and pipes, while the bytes are storage only).
    /// </summary>
    /// <returns>
    /// False if either byte line is missing or malformed (the byte values are then 0). The call counts are judged
    /// on their own: <see cref="PidIo.HasCalls"/>.
    /// </returns>
    public static bool TryParseIo(ReadOnlySpan<byte> content, out PidIo io)
    {
        io = default;
        var found = 0;
        var malformedBytes = false;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            if (TryField(line, "read_bytes:"u8, out var value, out var valid))
            {
                malformedBytes |= !valid;
                io.ReadBytes = value;
                found |= 1;
            }
            else if (TryField(line, "write_bytes:"u8, out value, out valid))
            {
                malformedBytes |= !valid;
                io.WriteBytes = value;
                found |= 2;
            }
            else if (TryField(line, "syscr:"u8, out value, out valid) && valid)
            {
                io.ReadCalls = value;
                found |= 4;
            }
            else if (TryField(line, "syscw:"u8, out value, out valid) && valid)
            {
                io.WriteCalls = value;
                found |= 8;
            }
        }

        io.HasCalls = (found & 12) == 12;
        if (malformedBytes || (found & 3) != 3)
        {
            io.ReadBytes = 0;
            io.WriteBytes = 0;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads <c>VmHWM</c> ("high water mark": the peak resident set, Task Manager's "Peak working set") from
    /// <c>/proc/&lt;pid&gt;/status</c>, in bytes. Kernel threads and zombies have no such line.
    /// </summary>
    public static bool TryParsePeakResident(ReadOnlySpan<byte> status, out ulong bytes)
    {
        bytes = 0;
        var lines = new LineReader(status);
        while (lines.TryReadLine(out var line))
        {
            if (!line.StartsWith("VmHWM:"u8))
            {
                continue;
            }

            // "VmHWM:\t    3484 kB": always kB (the kernel's show_val_kb).
            var tokens = new TokenReader(line["VmHWM:"u8.Length..]);
            if (tokens.TryNextUInt64(out var kilobytes) && tokens.TryNext(out var unit) && unit.SequenceEqual("kB"u8) &&
                kilobytes <= ulong.MaxValue / 1024)
            {
                bytes = kilobytes * 1024;
                return true;
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// Matches "<paramref name="name"/> &lt;number&gt;"; <paramref name="valid"/> tells whether the number parsed.
    /// </summary>
    private static bool TryField(ReadOnlySpan<byte> line, ReadOnlySpan<byte> name, out ulong value, out bool valid)
    {
        value = 0;
        valid = false;
        if (!line.StartsWith(name))
        {
            return false;
        }

        valid = Ascii.TryParseUInt64(Ascii.Trim(line[name.Length..]), out value);
        return true;
    }

    /// <summary>
    /// Reads the effective user id from <c>/proc/&lt;pid&gt;/status</c> (<c>Uid: real effective saved fs</c>), the id
    /// <c>ps</c> and <c>top</c> show as the owner.
    /// </summary>
    public static bool TryParseEffectiveUid(ReadOnlySpan<byte> status, out uint uid)
    {
        uid = 0;
        var lines = new LineReader(status);
        while (lines.TryReadLine(out var line))
        {
            if (!line.StartsWith("Uid:"u8))
            {
                continue;
            }

            var tokens = new TokenReader(line["Uid:"u8.Length..]);
            if (tokens.Skip(1) && tokens.TryNextUInt64(out var effective) && effective <= uint.MaxValue)
            {
                uid = (uint)effective;
                return true;
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// Reads <c>/proc/&lt;pid&gt;/loginuid</c>: the user who logged in (audit login uid), kept across <c>su</c> and
    /// <c>sudo</c> and inherited by every child of the login session.
    /// </summary>
    /// <returns>False when unset (<c>(uid_t)-1</c>: the process descends from no login, like boot-time daemons).</returns>
    public static bool TryParseLoginUid(ReadOnlySpan<byte> content, out uint uid)
    {
        uid = 0;
        if (!Ascii.TryParseUInt64(Ascii.Trim(content), out var value) || value >= uint.MaxValue)
        {
            return false;
        }

        uid = (uint)value;
        return true;
    }

    /// <summary>
    /// The systemd unit of a process from <c>/proc/&lt;pid&gt;/cgroup</c>: the innermost path segment ending in
    /// <c>.service</c> or <c>.scope</c> (<c>sshd.service</c>, <c>session-2.scope</c>, an app scope inside the user
    /// manager). Reads the unified line (<c>0::</c>) first, then the systemd v1 hierarchy (<c>name=systemd</c>).
    /// </summary>
    /// <returns>Null without systemd, in the root cgroup (containers) or for a slice-only path.</returns>
    public static string? SystemdUnit(ReadOnlySpan<byte> cgroup)
    {
        var unit = UnitOfHierarchy(cgroup, "0::"u8);
        if (unit.IsEmpty)
        {
            var lines = new LineReader(cgroup);
            while (unit.IsEmpty && lines.TryReadLine(out var line))
            {
                var at = line.IndexOf(":name=systemd:"u8);
                if (at >= 0)
                {
                    unit = InnermostUnit(line[(at + ":name=systemd:"u8.Length)..]);
                }
            }
        }

        return unit.IsEmpty ? null : System.Text.Encoding.UTF8.GetString(unit);
    }

    private static ReadOnlySpan<byte> UnitOfHierarchy(ReadOnlySpan<byte> cgroup, ReadOnlySpan<byte> prefix)
    {
        var lines = new LineReader(cgroup);
        while (lines.TryReadLine(out var line))
        {
            if (line.StartsWith(prefix))
            {
                return InnermostUnit(line[prefix.Length..]);
            }
        }

        return [];
    }

    private static ReadOnlySpan<byte> InnermostUnit(ReadOnlySpan<byte> path)
    {
        path = Ascii.Trim(path);
        while (!path.IsEmpty)
        {
            var slash = path.LastIndexOf((byte)'/');
            var segment = path[(slash + 1)..];
            if (segment.EndsWith(".service"u8) || segment.EndsWith(".scope"u8))
            {
                return segment;
            }

            path = slash < 0 ? [] : path[..slash];
        }

        return [];
    }

    /// <summary>
    /// Turns <c>/proc/&lt;pid&gt;/cmdline</c> (arguments separated and terminated by NUL) into one line with spaces.
    /// A process that rewrote its arguments (setproctitle) may use spaces and no NULs; that is kept as it is.
    /// </summary>
    /// <returns>Null when empty (kernel threads, zombies).</returns>
    public static string? JoinCommandLine(ReadOnlySpan<byte> content)
    {
        while (!content.IsEmpty && content[^1] == 0)
        {
            content = content[..^1];
        }

        if (content.IsEmpty)
        {
            return null;
        }

        var text = System.Text.Encoding.UTF8.GetString(content);
        return text.Replace('\0', ' ');
    }

    /// <summary>The first argument of a command line file (argv[0]), or empty.</summary>
    public static ReadOnlySpan<byte> FirstArgument(ReadOnlySpan<byte> content)
    {
        var end = content.IndexOf((byte)0);
        return end < 0 ? content : content[..end];
    }

    /// <summary>Parses <c>/etc/passwd</c> (<c>name:password:uid:gid:gecos:home:shell</c>) into uid → name.</summary>
    /// <remarks>The first entry for a uid wins, as with <c>getpwuid</c>.</remarks>
    public static Dictionary<uint, string> ParsePasswd(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var users = new Dictionary<uint, string>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || line[0] is '#' or '+' or '-')
            {
                continue;
            }

            var fields = line.Split(':');
            if (fields.Length >= 3 && fields[0].Length > 0 &&
                uint.TryParse(fields[2], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var uid))
            {
                users.TryAdd(uid, fields[0]);
            }
        }

        return users;
    }

    private static bool TryNextInt32(ref TokenReader tokens, out int value)
    {
        value = 0;
        if (!TryNextInt64(ref tokens, out var wide) || wide is < int.MinValue or > int.MaxValue)
        {
            return false;
        }

        value = (int)wide;
        return true;
    }

    private static bool TryNextInt64(ref TokenReader tokens, out long value)
    {
        value = 0;
        return tokens.TryNext(out var token) && Ascii.TryParseInt64(token, out value);
    }
}
