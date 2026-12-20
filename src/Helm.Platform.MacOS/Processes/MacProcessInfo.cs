using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Processes;

/// <summary>
/// Per-process reads shared by the source and process control. Stateless and allocation-free, so safe from any
/// thread.
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class MacProcessInfo
{
    /// <summary>
    /// Everything per tick in one call. Only for the caller's own processes, or any process as root: XNU checks
    /// "same user" for this flavor (bsd/kern/proc_info.c, proc_security_policy with CHECK_SAME_USER).
    /// </summary>
    public static bool TryReadTaskAllInfo(int pid, out ProcTaskAllInfo info)
    {
        ProcTaskAllInfo buffer;
        var size = sizeof(ProcTaskAllInfo);
        var filled = LibProc.ProcPidInfo(pid, LibProc.ProcPidTaskAllInfo, 0, &buffer, size);
        info = filled == size ? buffer : default;
        return filled == size;
    }

    /// <summary><c>kinfo_proc</c> of any process (no same-user check): parent, start time, user, short name.</summary>
    public static bool TryReadKinfo(int pid, out KinfoProc info)
    {
        KinfoProc buffer;
        var mib = stackalloc int[4] { LibProc.CtlKern, LibProc.KernProc, LibProc.KernProcPid, pid };
        nuint length = (nuint)sizeof(KinfoProc);
        // A pid that does not exist yields success with length 0.
        var ok = NativeMethods.Sysctl(mib, 4, &buffer, &length, null, 0) == 0 &&
            length == (nuint)sizeof(KinfoProc) && buffer.Pid == pid;
        info = ok ? buffer : default;
        return ok;
    }

    public static bool TryReadRusage(int pid, out RusageInfoV2 info)
    {
        RusageInfoV2 buffer;
        var ok = LibProc.ProcPidRusage(pid, LibProc.RusageInfoV2Flavor, &buffer) == 0;
        info = ok ? buffer : default;
        return ok;
    }

    /// <summary>The start time HELM identifies the process by: UTC <see cref="DateTime"/> ticks.</summary>
    /// <remarks>
    /// <c>pbi_start_tvsec/usec</c> and <c>kinfo_proc.p_starttime</c> are both copies of the kernel's
    /// <c>p_start</c>, so either path gives the same value.
    /// </remarks>
    public static bool TryGetStartTime(int pid, out long startTimeTicks)
    {
        if (TryReadTaskAllInfo(pid, out var all))
        {
            startTimeTicks = ProcessStartTime.FromTimeval(all.Bsd.StartSeconds, all.Bsd.StartMicroseconds);
            return true;
        }

        if (TryReadKinfo(pid, out var kinfo))
        {
            startTimeTicks = ProcessStartTime.FromTimeval((ulong)kinfo.StartSeconds, (ulong)kinfo.StartMicroseconds);
            return true;
        }

        startTimeTicks = 0;
        return false;
    }

    /// <summary>The executable path (<c>PROC_PIDPATHINFO</c> has no same-user check), or null.</summary>
    public static string? GetPath(int pid)
    {
        var buffer = stackalloc byte[LibProc.ProcPidPathMaxSize];
        var length = LibProc.ProcPidPath(pid, buffer, LibProc.ProcPidPathMaxSize);
        return length > 0 ? System.Text.Encoding.UTF8.GetString(buffer, length) : null;
    }

    /// <summary><c>KERN_ARGMAX</c>: the largest <c>KERN_PROCARGS2</c> buffer (1 MiB on current macOS), or 0.</summary>
    public static int GetArgumentMax()
    {
        var mib = stackalloc int[2] { LibProc.CtlKern, LibProc.KernArgMax };
        int argMax;
        nuint size = sizeof(int);
        return NativeMethods.Sysctl(mib, 2, &argMax, &size, null, 0) == 0 && argMax > 0 ? argMax : 0;
    }

    /// <summary>
    /// The command line from <c>KERN_PROCARGS2</c> (own processes, or root), or null. <paramref name="buffer"/> must
    /// hold <c>KERN_ARGMAX</c> bytes; the caller keeps it, so this allocates only the resulting string.
    /// </summary>
    public static string? GetCommandLine(int pid, byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var mib = stackalloc int[3] { LibProc.CtlKern, LibProc.KernProcArgs2, pid };
        nuint length = (nuint)buffer.Length;
        fixed (byte* pointer = buffer)
        {
            if (NativeMethods.Sysctl(mib, 3, pointer, &length, null, 0) != 0)
            {
                return null;
            }
        }

        return MacProcArgs.JoinArguments(buffer.AsSpan(0, (int)Math.Min(length, (nuint)buffer.Length)));
    }

    /// <summary>User name of a uid via <c>getpwuid_r</c> (directory services included), or the number.</summary>
    public static string GetUserName(uint uid)
    {
        Passwd passwd;
        Passwd* result = null;
        var buffer = stackalloc byte[4096];
        if (LibProc.GetPwUidR(uid, &passwd, buffer, 4096, &result) == 0 && result is not null &&
            result->Name is not null)
        {
            return Marshal.PtrToStringUTF8((nint)result->Name) ??
                uid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return uid.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A NUL-terminated name field of at most <paramref name="capacity"/> bytes.</summary>
    public static string FixedString(byte* field, int capacity)
    {
        var span = new ReadOnlySpan<byte>(field, capacity);
        var end = span.IndexOf((byte)0);
        return System.Text.Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }
}

/// <summary>
/// Mach absolute time units to <see cref="TimeSpan"/> ticks. <c>mach_timebase_info</c> is 125/3 on Apple Silicon
/// (24 MHz) and 1/1 on Intel.
/// </summary>
/// <remarks>
/// An x86_64 build running under Rosetta 2 sees a translated 1/1 timebase while <c>proc_pidinfo</c> reports native
/// Apple Silicon units, so its CPU times would be 41.67 times too small. Ship the arm64 build on Apple Silicon.
/// </remarks>
internal readonly struct MachTime
{
    private readonly double _ticksPerUnit;

    public MachTime(uint numer, uint denom)
    {
        ArgumentOutOfRangeException.ThrowIfZero(numer);
        ArgumentOutOfRangeException.ThrowIfZero(denom);
        // ns per unit = numer / denom; a TimeSpan tick is 100 ns.
        _ticksPerUnit = numer / (denom * 100.0);
    }

    /// <summary>Monotonic for a monotonic input: a positive constant factor, then truncation.</summary>
    public ulong ToTimeSpanTicks(ulong units) => (ulong)(units * _ticksPerUnit);
}

/// <summary>The start time HELM identifies a process by, from the kernel's <c>timeval</c>. Pure.</summary>
internal static class ProcessStartTime
{
    /// <summary>Unix seconds and microseconds to UTC <see cref="DateTime"/> ticks.</summary>
    public static long FromTimeval(ulong seconds, ulong microseconds) =>
        DateTime.UnixEpoch.Ticks + ((long)seconds * TimeSpan.TicksPerSecond) +
        ((long)microseconds * TimeSpan.TicksPerMicrosecond);
}
