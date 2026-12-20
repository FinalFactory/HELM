using System.Globalization;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// Which processors exist and which package each belongs to, from <c>/sys/devices/system/cpu</c>. Shared by the CPU
/// source and the hwmon provider (which maps CPU temperature chips to packages). Discovery only; allocates.
/// </summary>
internal static class CpuTopology
{
    public static string CpuDirectory(LinuxPlatformOptions options) =>
        Path.Combine(options.SysRoot, "devices", "system", "cpu");

    /// <summary>
    /// The processors that physically exist: <c>present</c> (online and offline ones), else <c>possible</c>, or null
    /// when sysfs has neither. <c>possible</c> alone is too wide: it includes hot-plug slots the firmware advertises
    /// ("smpboot: Allowing 64 CPUs, 32 hotplug CPUs") and a VM's hot-add reserve, which are not processors.
    /// </summary>
    public static int[]? ReadProcessorNumbers(string cpuDirectory) =>
        CpuList.Parse(SysFile.ReadAllTextOrNull(Path.Combine(cpuDirectory, "present"))) ??
        CpuList.Parse(SysFile.ReadAllTextOrNull(Path.Combine(cpuDirectory, "possible")));

    /// <summary>A <c>cpuN/topology</c> value (<c>physical_package_id</c>, <c>core_id</c>), or null if unknown.</summary>
    /// <remarks>Offline processors have no topology directory.</remarks>
    public static int? ReadTopology(string cpuDirectory, int cpu, string attribute) =>
        int.TryParse(SysFile.ReadAllTextOrNull(Path.Combine(cpuDirectory,
                string.Create(CultureInfo.InvariantCulture, $"cpu{cpu}"), "topology", attribute)),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : null;

    /// <summary>Number of distinct CPU packages (sockets), or 0 when the topology is unknown.</summary>
    public static int CountPackages(LinuxPlatformOptions options)
    {
        var cpuDirectory = CpuDirectory(options);
        var cpus = ReadProcessorNumbers(cpuDirectory);
        if (cpus is null)
        {
            return 0;
        }

        var packages = new HashSet<int>();
        foreach (var cpu in cpus)
        {
            if (ReadTopology(cpuDirectory, cpu, "physical_package_id") is { } package)
            {
                packages.Add(package);
            }
        }

        return packages.Count;
    }
}
