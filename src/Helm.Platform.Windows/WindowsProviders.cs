using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Providers;
using Helm.Platform.Windows.Providers.D3dkmt;
using Helm.Platform.Windows.Providers.Emi;

namespace Helm.Platform.Windows;

/// <summary>Registers the Windows-only sensor providers (GPU, thermal zones, system activity, battery).</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsProviders
{
    public static void Register(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        TryRegister(builder, new ModuleInfo("windows.gpu", "GPU engines (Windows)",
                "Utilization per engine and video memory for every GPU, from Windows performance counters.",
                Cost: "~1.4 ms per sample"),
            GpuProvider.Probe, static () => new GpuProvider());
        TryRegister(builder, new ModuleInfo("windows.thermal", "ACPI thermal zones",
                "Temperatures the firmware reports through ACPI. Often coarse or static on desktops."),
            ThermalZoneProvider.Probe, static () => new ThermalZoneProvider());
        TryRegister(builder, new ModuleInfo("windows.system", "System activity (Windows)",
                "Context switches, system calls, page faults, processes, threads and handles.",
                Cost: "~0.5 ms per sample"),
            static () => null, static () => new SystemActivityProvider());
        // Registered without a battery too (see BatteryProvider): a UPS can be plugged in later.
        TryRegister(builder, new ModuleInfo("windows.battery", "Battery and UPS",
                "Charge level, power and time remaining of batteries and UPS devices."),
            BatteryProvider.Probe, static () => new BatteryProvider());
        TryRegister(builder, new ModuleInfo("windows.emi", "CPU power (Energy Meter Interface)",
                "CPU package and per-core power from the processor's energy counters, read through Windows' built-in " +
                "energy meters. No driver or administrator rights needed.",
                Cost: "~0.05 ms CPU per sample (waits up to ~1.5 ms); per-core power on demand"),
            EnergyMeterProvider.Probe, static () => new EnergyMeterProvider());
        TryRegister(builder, new ModuleInfo("windows.gpu.sensors", "GPU temperature and fan (Windows)",
                "Temperature, fan speed, clocks and voltage that the GPU driver reports to Windows, for every vendor.",
                Cost: "~1 µs per 2 s; engine clock on demand (~1 ms)"),
            GpuPerfDataProvider.Probe, static () => new GpuPerfDataProvider());
    }

    /// <summary>
    /// Probes at configure time so the reason for a missing provider reaches the diagnostics, and keeps one
    /// failing probe from stopping the other registrations.
    /// </summary>
    private static void TryRegister(PlatformBuilder builder, ModuleInfo module, Func<string?> probe,
        Func<ISensorProvider> create)
    {
        string? reason;
        try
        {
            reason = probe();
        }
#pragma warning disable CA1031 // A broken optional provider is reported, never fatal for the backend.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            reason = $"{module.Id}: probe failed: {ex.GetType().Name}: {ex.Message}";
        }

        if (reason is null)
        {
            builder.AddModule(module, create);
        }
        else
        {
            builder.AddDiagnostic(reason);
        }
    }
}
