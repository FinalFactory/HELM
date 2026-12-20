using System.Text;
using Helm.Platform.Linux.IO;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Processes;

/// <summary>
/// Converts the units of <c>/proc/&lt;pid&gt;/stat</c>: clock ticks to <see cref="TimeSpan"/> ticks, start times
/// (clock ticks after boot) to UTC <see cref="DateTime"/> ticks, pages to bytes. Immutable, so the source (sampling
/// thread) and process control (UI thread) share one instance and compute identical start times, which is what makes
/// (pid, start time) a usable identity.
/// </summary>
internal sealed class ProcClock
{
    /// <summary>
    /// USER_HZ when it cannot be asked (fixture tests on other operating systems): the kernel fixes the clock tick
    /// unit that procfs exports at 100 on every architecture .NET runs on (x86, arm, arm64, riscv, loongarch, s390x,
    /// ppc64le), independent of CONFIG_HZ.
    /// </summary>
    public const long DefaultClockTicksPerSecond = 100;

    public const long DefaultPageSize = 4096;

    public ProcClock(long bootTimeUnixSeconds, long clockTicksPerSecond, long pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bootTimeUnixSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockTicksPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        BootTimeTicks = DateTimeOffset.FromUnixTimeSeconds(bootTimeUnixSeconds).UtcTicks;
        ClockTicksPerSecond = clockTicksPerSecond;
        PageSize = (ulong)pageSize;
    }

    /// <summary>Boot time in UTC <see cref="DateTime"/> ticks (whole seconds, as <c>btime</c> has it).</summary>
    public long BootTimeTicks { get; }

    public long ClockTicksPerSecond { get; }

    public ulong PageSize { get; }

    /// <summary>
    /// Reads <c>btime</c> from <c>{proc}/stat</c> once. Reading it once matters: the kernel derives it from the
    /// current wall clock minus uptime, so it can move by a second between reads (NTP slewing), and every start time
    /// computed in this session must stay identical.
    /// </summary>
    /// <returns>Null when <c>{proc}/stat</c> is unreadable or has no <c>btime</c>.</returns>
    public static ProcClock? TryCreate(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var stat = SysFile.ReadAllTextOrNull(Path.Combine(options.ProcRoot, "stat"));
        if (stat is null || !ProcStat.TryReadBootTime(Encoding.ASCII.GetBytes(stat), out var bootSeconds))
        {
            return null;
        }

        var clockTicks = DefaultClockTicksPerSecond;
        var pageSize = DefaultPageSize;
        if (ProcessNative.IsSupported)
        {
            var asked = (long)ProcessNative.SysConf(ProcessNative.ScClockTicks);
            if (asked > 0)
            {
                clockTicks = asked;
            }

            pageSize = Environment.SystemPageSize;
        }

        return new ProcClock(bootSeconds, clockTicks, pageSize);
    }

    /// <summary>Clock ticks to <see cref="TimeSpan"/> ticks.</summary>
    public ulong ToTimeSpanTicks(ulong clockTicks) =>
        (ulong)((UInt128)clockTicks * TimeSpan.TicksPerSecond / (ulong)ClockTicksPerSecond);

    /// <summary>Field 22 of the stat file (clock ticks after boot) to UTC <see cref="DateTime"/> ticks.</summary>
    public long ToStartTimeTicks(ulong startClockTicks) => BootTimeTicks + (long)ToTimeSpanTicks(startClockTicks);
}
