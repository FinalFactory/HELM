using System.Globalization;
using Helm.Core.Platform;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// CPU time per logical processor from the <c>cpuN</c> lines of <c>/proc/stat</c> (units of USER_HZ; only ratios
/// are used). The processor list is <c>/sys/devices/system/cpu/present</c> (falling back to <c>possible</c>, then to
/// the lines of <c>/proc/stat</c>), so a processor that goes offline keeps its slot and is written as zeros instead of
/// shifting the others, while hot-plug slots that hold no processor are not listed.
/// </summary>
/// <remarks>
/// Processors are numbered densely in ascending OS order: index <c>i</c> is CPU <see cref="CpuNumbers"/>[i]. That is
/// the OS number itself unless the list has holes.
/// </remarks>
internal sealed class LinuxCpuSource : ICpuSource, IDisposable
{
    private const CpuTimeFields AllFields = CpuTimeFields.User | CpuTimeFields.Nice | CpuTimeFields.System |
        CpuTimeFields.Idle | CpuTimeFields.IoWait | CpuTimeFields.Irq | CpuTimeFields.SoftIrq | CpuTimeFields.Steal;

    // /proc/stat holds one interrupt counter per IRQ line: several KiB on large machines. Start big enough to read
    // it in one pread on typical desktops; SysFile grows the buffer once if it is not.
    private const int StatBufferSize = 16 * 1024;

    private readonly SysFile _stat;
    private readonly int[] _cpuNumbers;
    private readonly int[] _indexOfCpu;

    private LinuxCpuSource(SysFile stat, int[] cpuNumbers, CpuInfo info)
    {
        _stat = stat;
        _cpuNumbers = cpuNumbers;
        Info = info;
        _indexOfCpu = new int[cpuNumbers[^1] + 1];
        Array.Fill(_indexOfCpu, -1);
        for (var i = 0; i < cpuNumbers.Length; i++)
        {
            _indexOfCpu[cpuNumbers[i]] = i;
        }
    }

    public CpuInfo Info { get; }

    public CpuTimeFields SupportedFields => AllFields;

    /// <summary>OS CPU number of each logical processor index.</summary>
    public IReadOnlyList<int> CpuNumbers => _cpuNumbers;

    /// <summary>Opens <c>/proc/stat</c> and reads the static CPU facts, or returns null if unreadable.</summary>
    public static LinuxCpuSource? TryCreate(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var stat = SysFile.TryOpen(Path.Combine(options.ProcRoot, "stat"), StatBufferSize);
        if (stat is null)
        {
            return null;
        }

        try
        {
            if (!stat.TryRead(out var content))
            {
                stat.Dispose();
                return null;
            }

            var cpuDirectory = CpuTopology.CpuDirectory(options);
            // Without sysfs (some sandboxes), the processors listed in /proc/stat are the best honest answer.
            var cpuNumbers = CpuTopology.ReadProcessorNumbers(cpuDirectory) ?? CpuNumbersIn(content);
            if (cpuNumbers.Length == 0)
            {
                stat.Dispose();
                return null;
            }

            var info = CpuInfoReader.Read(options, cpuDirectory, cpuNumbers);
            return new LinuxCpuSource(stat, cpuNumbers, info);
        }
        catch
        {
            stat.Dispose();
            throw;
        }
    }

    public bool TryReadTimes(Span<CpuTimes> perProcessor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(perProcessor.Length, _cpuNumbers.Length, nameof(perProcessor));
        if (!_stat.TryRead(out var content))
        {
            return false;
        }

        // Offline processors have no line: they stay all zeros, as the contract asks.
        perProcessor.Clear();
        var any = false;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line) && ProcStat.IsCpuLine(line))
        {
            if (ProcStat.TryParseCpuLine(line, out var cpu, out var times) && cpu < _indexOfCpu.Length &&
                _indexOfCpu[cpu] is var index and >= 0)
            {
                perProcessor[index] = times;
                any = true;
            }
        }

        return any;
    }

    public void Dispose() => _stat.Dispose();

    private static int[] CpuNumbersIn(ReadOnlySpan<byte> content)
    {
        var cpus = new SortedSet<int>();
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line) && ProcStat.IsCpuLine(line))
        {
            if (ProcStat.TryParseCpuLine(line, out var cpu, out _))
            {
                cpus.Add(cpu);
            }
        }

        return [.. cpus];
    }
}

/// <summary>Static CPU facts from <c>/proc/cpuinfo</c> and the sysfs topology. Discovery only; allocates.</summary>
internal static class CpuInfoReader
{
    public static CpuInfo Read(LinuxPlatformOptions options, string cpuDirectory, int[] cpuNumbers)
    {
        var fields = ReadCpuInfoFields(Path.Combine(options.ProcRoot, "cpuinfo"));
        // x86 has "model name"; 32-bit ARM kernels and boards name the SoC or board in "Model"/"Hardware".
        var model = First(fields, "model name") ?? First(fields, "Model") ?? First(fields, "Hardware") ?? "CPU";
        var vendor = First(fields, "vendor_id") ?? ArmImplementer(First(fields, "CPU implementer")) ?? "";

        var cores = new HashSet<(int Package, int Core)>();
        var packages = new int?[cpuNumbers.Length];
        for (var i = 0; i < cpuNumbers.Length; i++)
        {
            // Offline processors have no topology directory; they are simply not counted.
            var package = CpuTopology.ReadTopology(cpuDirectory, cpuNumbers[i], "physical_package_id");
            var core = CpuTopology.ReadTopology(cpuDirectory, cpuNumbers[i], "core_id");
            packages[i] = package;
            if (package is { } p && core is { } c)
            {
                cores.Add((p, c));
            }
        }

        return new CpuInfo(model, vendor, cpuNumbers.Length, cores.Count, PackageMap(packages));
    }

    /// <summary>
    /// Package index per processor, renumbered densely (0, 1, …) in ascending kernel package id order.
    /// Null when there is a single package or no topology. A processor whose package is unknown (offline) is put in
    /// package 0: it has no values anyway, and the map only decides where its (unavailable) sensors appear.
    /// </summary>
    private static int[]? PackageMap(int?[] packages)
    {
        var distinct = packages.Where(static p => p.HasValue).Select(static p => p!.Value).Distinct().Order()
            .ToList();
        if (distinct.Count <= 1)
        {
            return null;
        }

        return [.. packages.Select(p => p is { } id ? distinct.IndexOf(id) : 0)];
    }

    private static List<KeyValuePair<string, string>> ReadCpuInfoFields(string path)
    {
        var result = new List<KeyValuePair<string, string>>();
        var text = SysFile.ReadAllTextOrNull(path);
        if (text is null)
        {
            return result;
        }

        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var value = line[(colon + 1)..].Trim();
            if (value.Length > 0)
            {
                result.Add(new(line[..colon].Trim(), value));
            }
        }

        return result;
    }

    private static string? First(List<KeyValuePair<string, string>> fields, string key) =>
        fields.FirstOrDefault(f => f.Key.Equals(key, StringComparison.Ordinal)).Value;

    /// <summary>Maps the ARM "CPU implementer" code to its vendor; unknown codes are shown as reported.</summary>
    private static string? ArmImplementer(string? code)
    {
        if (code is null)
        {
            return null;
        }

        var hex = code.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? code.AsSpan(2) : code.AsSpan();
        if (!int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var implementer))
        {
            return code;
        }

        return implementer switch
        {
            0x41 => "ARM",
            0x42 => "Broadcom",
            0x43 => "Cavium",
            0x48 => "HiSilicon",
            0x4e => "NVIDIA",
            0x51 => "Qualcomm",
            0x53 => "Samsung",
            0x61 => "Apple",
            0xc0 => "Ampere",
            _ => code,
        };
    }
}
