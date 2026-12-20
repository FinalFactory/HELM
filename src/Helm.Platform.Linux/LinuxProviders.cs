using Helm.Core.Platform;
using Helm.Platform.Linux.Providers;

namespace Helm.Platform.Linux;

/// <summary>Registers Linux-specific sensor providers (hwmon, power supply, PSI, DRM GPUs).</summary>
internal static class LinuxProviders
{
    public static void Register(PlatformBuilder builder, LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        // Hardware that can be hotplugged (USB coolers and fan hubs, drivers loaded later, NVMe and USB disks, eGPUs,
        // Bluetooth peripherals with batteries) is always registered: these providers start with whatever exists,
        // possibly nothing, rescan their class directory at a throttled cadence and explain an empty result in their
        // own diagnostics.
        builder.AddModule(new ModuleInfo("linux.hwmon", "Hardware monitors (hwmon)",
                "Temperatures, fans, voltages and power from the kernel's hwmon drivers (CPU, GPU, mainboard, coolers)."),
            () => new HwmonProvider(options, set: HwmonChipSet.General));
        builder.AddModule(new ModuleInfo("linux.hwmon.storage", "Drive temperatures",
                "NVMe and SATA drive temperatures, read every 10 s because each read is a command to the drive."),
            () => new HwmonProvider(options, set: HwmonChipSet.Storage));

        // PSI is a kernel feature: it is there from boot or not at all.
        try
        {
            if (PressureProvider.IsAvailable(options))
            {
                builder.AddModule(new ModuleInfo("linux.psi", "Pressure stall information",
                        "Share of time tasks waited for CPU, memory or I/O (PSI): the best single signal for 'feels slow'."),
                    () => PressureProvider.TryCreate(options));
            }
            else
            {
                builder.AddDiagnostic("Linux PSI: " + PressureProvider.PressureDirectory(options) + " is not " +
                    "readable (kernel without CONFIG_PSI, or booted with psi=0); CPU, memory and I/O pressure are " +
                    "not available.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            builder.AddDiagnostic($"Linux PSI: {ex.GetType().Name}: {ex.Message}");
        }

        builder.AddModule(new ModuleInfo("linux.power", "Batteries",
                "Charge level, power and time remaining from the kernel's power_supply class."),
            () => new BatteryProvider(options));
        builder.AddModule(new ModuleInfo("linux.drm", "AMD GPUs (amdgpu)",
                "GPU load, video memory and core clock that the amdgpu driver exposes in sysfs."),
            () => new DrmGpuProvider(options));
    }
}
