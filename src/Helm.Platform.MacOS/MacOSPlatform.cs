using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.MacOS.Network;
using Helm.Platform.MacOS.Power;
using Helm.Platform.MacOS.Storage;

namespace Helm.Platform.MacOS;

/// <summary>
/// macOS backend: Mach host statistics, sysctl, IOKit and notify(3). Everything here is public API and works without
/// root. No <see cref="ICpuFrequencySource"/> is registered: Apple Silicon has no public API for the current core
/// clock and Intel's <c>hw.cpufrequency</c> is only the nominal frequency.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacOSPlatform : IPlatformBackend
{
    internal const string PerProcessGpuDiagnostic = "Per-process GPU use is not available on macOS: there is no " +
        "public API for it (Activity Monitor uses private IOKit accounting).";

    internal const string PerProcessTrafficDiagnostic = "Per-process network traffic is not available on macOS: " +
        "per-connection byte counts come from the private NetworkStatistics framework. Connections are listed " +
        "without byte counts.";

    public string Name => "macos";

    /// <summary>
    /// Current process physical footprint (<c>ri_phys_footprint</c>), matching Activity Monitor's "Memory", or 0 when
    /// unavailable. Used by self-accounting because .NET's <c>Process.PrivateMemorySize64</c> returns 0 on macOS.
    /// </summary>
    public static ulong ReadOwnPrivateMemoryBytes() =>
        Processes.MacProcessInfo.TryReadRusage(Environment.ProcessId, out var rusage) ? rusage.PhysicalFootprint : 0;

    public void Configure(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var host = TryCreate(builder, "Host information", static () => new MacHostInfo());
        if (host is not null)
        {
            builder.AddFeature<IHostInfo>(host);
        }

        Register<ICpuSource>(builder, "CPU times", static () => new MacCpuSource());
        Register<IMemorySource>(builder, "Memory statistics", static () => new MacMemorySource());
        if (TryCreate(builder, "Disk statistics", static () => new MacDiskSource()) is { } disks)
        {
            // Registered even without disks: the source rescans every 30 s and reports the first one as a change.
            builder.AddFeature<IDiskSource>(disks);
            if (disks.Disks.Count == 0)
            {
                builder.AddDiagnostic("Disks: no IOBlockStorageDriver with a whole-disk IOMedia was found; " +
                    "HELM keeps looking every 30 s.");
            }
        }

        if (TryCreate(builder, "Network statistics", static () => new MacNetworkSource()) is { } network)
        {
            builder.AddFeature<INetworkSource>(network);
            if (network.Format == InterfaceListFormat.RouteMessages)
            {
                builder.AddDiagnostic("Network: net.link.generic.ifalldata is not readable; byte counters come from " +
                    "NET_RT_IFLIST2, which macOS rounds to 1 KiB (and truncates to 32 bits since macOS 13) for apps " +
                    "that are not part of the OS. Low rates are coarse.");
            }
        }

        // Processes: libproc counters; control sends SIGTERM and sets nice values.
        if (TryCreate(builder, "Processes", static () => new Processes.MacProcessSource()) is { } processes)
        {
            builder.AddFeature<Core.Processes.IProcessSource>(processes);
            builder.AddFeature<Core.Processes.IProcessControl>(new Processes.MacProcessControl());
        }

        // Connections (libproc socket info) and the Application Firewall; no per-process GPU or traffic.
        Register<Core.Network.INetworkConnectionSource>(builder, "Connections",
            static () => new MacConnectionSource());
        var isRoot = Processes.LibProc.GetEffectiveUserId() == 0;
        if (Firewall.MacFirewall.TryCreate(SystemInfo.ProcessCommandRunner.Instance, isRoot) is { } firewall)
        {
            builder.AddFeature<Core.Network.IFirewall>(firewall);
        }
        else
        {
            builder.AddDiagnostic("Firewall: " + Firewall.MacFirewall.SocketFilter + " not found.");
        }

        builder.AddDiagnostic(PerProcessGpuDiagnostic);
        builder.AddDiagnostic(PerProcessTrafficDiagnostic);

        // System lists (launchd jobs, LaunchAgents, utmpx users) and what macOS does not offer.
        SystemInfo.MacSystemInfo.Register(builder);

        // The factories run when providers are created; a null result means "not on this machine".
        builder.AddModule(new ModuleInfo("macos.battery", "Battery",
                "Charge level, power and time remaining of the internal battery."),
            static () => MacBatteryProvider.TryCreate());
        var hostName = host?.HostName is { Length: > 0 } name ? name : Environment.MachineName;
        builder.AddModule(new ModuleInfo("macos.thermal-pressure", "Thermal pressure",
                "How hard macOS is throttling for heat (nominal, moderate, heavy, trapping, sleeping)."),
            () => MacThermalPressureProvider.TryCreate(hostName));
    }

    private static void Register<TFeature>(PlatformBuilder builder, string what, Func<TFeature> create)
        where TFeature : class
    {
        if (TryCreate(builder, what, create) is { } feature)
        {
            builder.AddFeature(feature);
        }
    }

    private static T? TryCreate<T>(PlatformBuilder builder, string what, Func<T> create)
        where T : class
    {
        try
        {
            return create();
        }
#pragma warning disable CA1031 // One unavailable source must not stop the others from registering.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            builder.AddDiagnostic($"{what} not available: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
