using Helm.Core.Platform;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>Allocation-free parsing of <c>/proc/stat</c>.</summary>
internal static class ProcStat
{
    /// <summary>
    /// Parses a per-processor line <c>cpuN user nice system idle iowait irq softirq steal [guest guest_nice]</c>.
    /// Guest time is already included in user and nice, so it is ignored to keep the fields disjoint.
    /// </summary>
    /// <returns>False for the aggregate <c>cpu</c> line, other lines, and malformed lines.</returns>
    public static bool TryParseCpuLine(ReadOnlySpan<byte> line, out int cpu, out CpuTimes times)
    {
        times = default;
        cpu = -1;
        var tokens = new TokenReader(line);
        if (!tokens.TryNext(out var label) || !IsProcessorLabel(label) ||
            !Ascii.TryParseUInt64(label[3..], out var number) || number > int.MaxValue)
        {
            return false;
        }

        if (!tokens.TryNextUInt64(out times.User) || !tokens.TryNextUInt64(out times.Nice) ||
            !tokens.TryNextUInt64(out times.System) || !tokens.TryNextUInt64(out times.Idle) ||
            !tokens.TryNextUInt64(out times.IoWait) || !tokens.TryNextUInt64(out times.Irq) ||
            !tokens.TryNextUInt64(out times.SoftIrq) || !tokens.TryNextUInt64(out times.Steal))
        {
            times = default;
            return false;
        }

        cpu = (int)number;
        return true;
    }

    /// <summary>True while <paramref name="line"/> is still in the leading block of <c>cpu</c> lines.</summary>
    public static bool IsCpuLine(ReadOnlySpan<byte> line) => line.StartsWith("cpu"u8);

    /// <summary>Finds <c>btime</c> (boot time in seconds since the Unix epoch).</summary>
    public static bool TryReadBootTime(ReadOnlySpan<byte> content, out long unixSeconds)
    {
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            var tokens = new TokenReader(line);
            if (tokens.TryNext(out var key) && key.SequenceEqual("btime"u8) && tokens.TryNext(out var value) &&
                Ascii.TryParseInt64(value, out unixSeconds) && unixSeconds > 0)
            {
                return true;
            }
        }

        unixSeconds = 0;
        return false;
    }

    private static bool IsProcessorLabel(ReadOnlySpan<byte> label) =>
        label.Length > 3 && label.StartsWith("cpu"u8) && char.IsAsciiDigit((char)label[3]);
}
