using System.Globalization;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// Parses the kernel's CPU list format (<c>/sys/devices/system/cpu/possible</c>, <c>online</c>, …):
/// comma-separated numbers and inclusive ranges, for example <c>0-31</c> or <c>0,2-5,8</c>.
/// </summary>
internal static class CpuList
{
    // Linux supports up to 8192 CPUs (CONFIG_NR_CPUS); anything above is a corrupt file, not a machine.
    private const int MaxCpuNumber = 8191;

    /// <summary>Returns the listed CPU numbers sorted ascending without duplicates, or null if malformed.</summary>
    public static int[]? Parse(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var cpus = new SortedSet<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', StringComparison.Ordinal);
            var first = dash < 0 ? part : part[..dash];
            var last = dash < 0 ? part : part[(dash + 1)..];
            if (!TryParseCpu(first, out var from) || !TryParseCpu(last, out var to) || to < from)
            {
                return null;
            }

            for (var cpu = from; cpu <= to; cpu++)
            {
                cpus.Add(cpu);
            }
        }

        return cpus.Count == 0 ? null : [.. cpus];
    }

    private static bool TryParseCpu(string text, out int cpu) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out cpu) && cpu <= MaxCpuNumber;
}
