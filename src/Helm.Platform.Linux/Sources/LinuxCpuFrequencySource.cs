using System.Globalization;
using Helm.Core.Platform;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// Current clock per logical processor from <c>/sys/devices/system/cpu/cpuN/cpufreq/scaling_cur_freq</c> (kHz).
/// Missing in most VMs and containers; then the source is not registered at all.
/// </summary>
internal sealed class LinuxCpuFrequencySource : ICpuFrequencySource, IDisposable
{
    private const double HertzPerKilohertz = 1000.0;

    // One open file per processor; null where the processor has no cpufreq policy (offline, or no driver).
    private readonly SysFile?[] _files;

    private LinuxCpuFrequencySource(SysFile?[] files) => _files = files;

    /// <summary>
    /// Opens the clock file of each processor in <paramref name="cpuNumbers"/> (logical index order), or returns
    /// null if no processor has one.
    /// </summary>
    public static LinuxCpuFrequencySource? TryCreate(LinuxPlatformOptions options, IReadOnlyList<int> cpuNumbers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(cpuNumbers);
        var cpuDirectory = Path.Combine(options.SysRoot, "devices", "system", "cpu");
        var files = new SysFile?[cpuNumbers.Count];
        var any = false;
        for (var i = 0; i < files.Length; i++)
        {
            files[i] = SysFile.TryOpen(Path.Combine(cpuDirectory,
                string.Create(CultureInfo.InvariantCulture, $"cpu{cpuNumbers[i]}"), "cpufreq", "scaling_cur_freq"),
                initialBufferSize: 64);
            any |= files[i] is not null;
        }

        return any ? new LinuxCpuFrequencySource(files) : null;
    }

    public bool TryReadFrequencies(Span<double> hertzPerProcessor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(hertzPerProcessor.Length, _files.Length,
            nameof(hertzPerProcessor));
        var any = false;
        for (var i = 0; i < _files.Length; i++)
        {
            if (_files[i] is { } file && file.TryReadInt64(out var kilohertz) && kilohertz > 0)
            {
                hertzPerProcessor[i] = kilohertz * HertzPerKilohertz;
                any = true;
            }
            else
            {
                hertzPerProcessor[i] = double.NaN;
            }
        }

        return any;
    }

    public void Dispose()
    {
        foreach (var file in _files)
        {
            file?.Dispose();
        }
    }
}
