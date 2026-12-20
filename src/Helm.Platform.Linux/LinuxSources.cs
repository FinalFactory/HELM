using Helm.Core.Platform;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux;

/// <summary>Registers the Linux implementations of the core domain sources and host info.</summary>
/// <remarks>
/// The sources only read files below <see cref="LinuxPlatformOptions"/> roots, so they also run against captured
/// fixtures on other operating systems; that is why they carry no <c>SupportedOSPlatform</c> attribute.
/// </remarks>
internal static class LinuxSources
{
    public static void Register(PlatformBuilder builder, LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        var proc = options.ProcRoot;
        var sys = options.SysRoot;

        LinuxCpuSource? cpu = null;
        if (TryAdd<ICpuSource>(builder, "CPU utilization", () => cpu = LinuxCpuSource.TryCreate(options),
                $"{proc}/stat is not readable") && cpu is not null)
        {
            var cpuNumbers = cpu.CpuNumbers;
            _ = TryAdd<ICpuFrequencySource>(builder, "CPU clocks",
                () => LinuxCpuFrequencySource.TryCreate(options, cpuNumbers),
                $"no {sys}/devices/system/cpu/cpu*/cpufreq/scaling_cur_freq (no cpufreq driver, usual in VMs)");
        }

        _ = TryAdd<IMemorySource>(builder, "Memory", () => LinuxMemorySource.TryCreate(options),
            $"{proc}/meminfo is not readable or has no MemTotal");
        _ = TryAdd<IDiskSource>(builder, "Disk I/O", () => LinuxDiskSource.TryCreate(options),
            $"{proc}/diskstats is not readable");
        _ = TryAdd<INetworkSource>(builder, "Network I/O", () => LinuxNetworkSource.TryCreate(options),
            $"{proc}/net/dev is not readable");
        _ = TryAdd<IHostInfo>(builder, "Host info", () => LinuxHostInfo.Create(options), "unreadable");

        // Processes: counters from {proc}/<pid>; control (signals, nice) only on a real Linux kernel.
        Processes.LinuxProcessSource? processes = null;
        if (TryAdd<Core.Processes.IProcessSource>(builder, "Processes",
                () => processes = Processes.LinuxProcessSource.TryCreate(options),
                $"{proc} cannot be listed or {proc}/stat has no btime") && processes is not null &&
            OperatingSystem.IsLinux())
        {
            var control = new Processes.LinuxProcessControl(options, processes.Clock);
            _ = TryAdd<Core.Processes.IProcessControl>(builder, "Process control", () => control, "unavailable");
        }
    }

    /// <summary>
    /// Creates and registers one feature. A failure is reported as a diagnostic and does not stop the others.
    /// </summary>
    /// <returns>True when the feature was registered.</returns>
    private static bool TryAdd<TFeature>(PlatformBuilder builder, string what, Func<TFeature?> create,
        string unavailableReason)
        where TFeature : class
    {
        TFeature? feature = null;
        try
        {
            feature = create();
            if (feature is null)
            {
                builder.AddDiagnostic($"{what} not available: {unavailableReason}.");
                return false;
            }

            builder.AddFeature(feature);
            return true;
        }
#pragma warning disable CA1031 // One unreadable source must not keep the others from registering.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            (feature as IDisposable)?.Dispose();
            builder.AddDiagnostic($"{what} not available: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
