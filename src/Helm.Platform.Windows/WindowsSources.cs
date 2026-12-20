using System.Runtime.Versioning;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Platform.Windows.Sources;

namespace Helm.Platform.Windows;

/// <summary>
/// Registers the Windows implementations of the core domain sources, host info, processes (with per-process GPU and,
/// when elevated, network traffic), network connections and the firewall.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSources
{
    public static void Register(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        WindowsCpuSource? cpu = null;
        TryRegister(builder, "CPU times", () =>
        {
            cpu = WindowsCpuSource.Create();
            builder.AddFeature<ICpuSource>(cpu);
        });

        if (cpu is not null)
        {
            var groups = cpu.Groups;
            TryRegister(builder, "CPU clocks", () =>
            {
                var frequency = WindowsCpuFrequencySource.TryCreate(groups, out var reason);
                if (frequency is null)
                {
                    builder.AddDiagnostic("CPU clocks are not available: " + reason);
                    return;
                }

                AddOrDispose<ICpuFrequencySource>(builder, frequency);
            });
        }

        TryRegister(builder, "Memory", () => builder.AddFeature<IMemorySource>(WindowsMemorySource.Create()));

        TryRegister(builder, "Disks", () =>
        {
            var disks = WindowsDiskSource.Create();
            if (disks.Disks.Count == 0)
            {
                builder.AddDiagnostic(@"Disks: no \\.\PhysicalDriveN could be opened; HELM keeps looking every 30 s.");
            }

            AddOrDispose<IDiskSource>(builder, disks);
        });

        TryRegister(builder, "Network", () => AddOrDispose<INetworkSource>(builder, WindowsNetworkSource.Create()));
        TryRegister(builder, "Host info", () => builder.AddFeature<IHostInfo>(WindowsHostInfo.Create()));

        TryRegister(builder, "Processes", () =>
        {
            var processes = Processes.WindowsProcessSource.Create();
            AddOrDispose<IProcessSource>(builder, processes);
            builder.AddFeature<IProcessSourceOptions>(processes);
            builder.AddFeature<IProcessControl>(new Processes.WindowsProcessControl());
        });

        TryRegister(builder, "Per-process GPU", () =>
        {
            var gpu = Processes.WindowsGpuProcessSource.TryCreate(out var reason);
            if (reason is not null)
            {
                builder.AddDiagnostic(reason);
            }

            if (gpu is not null)
            {
                AddMultiOrDispose<IProcessMetricSource>(builder, gpu);
            }
        });

        // Elevation is fixed for the process's lifetime, so it is decided once here.
        var elevated = Environment.IsPrivilegedProcess;
        TryRegister(builder, "Per-process network traffic", () =>
        {
            if (!elevated)
            {
                builder.AddDiagnostic(Network.WindowsNetworkTrafficSource.NeedsElevation);
                return;
            }

            var traffic = Network.WindowsNetworkTrafficSource.TryStart(out var failure);
            if (traffic is null)
            {
                builder.AddDiagnostic(failure ?? "Per-app network traffic is not available.");
                return;
            }

            AddMultiOrDispose<IProcessMetricSource>(builder, traffic);
        });

        TryRegister(builder, "Network connections", () =>
            builder.AddFeature<INetworkConnectionSource>(new Network.WindowsConnectionSource(measureBytes: elevated)));

        TryRegister(builder, "Firewall", () =>
            builder.AddFeature<IFirewall>(new Firewall.WindowsFirewall(new Firewall.NetshRunner(elevated), elevated)));

        // Services, startup items, user sessions and UI hang detection; each registers or adds its own diagnostic.
        TryRegister(builder, "System lists", () => SystemInfo.WindowsSystemLists.Register(builder));
    }

    private static void AddOrDispose<TFeature>(PlatformBuilder builder, TFeature feature)
        where TFeature : class
    {
        try
        {
            builder.AddFeature(feature);
        }
        catch
        {
            (feature as IDisposable)?.Dispose();
            throw;
        }
    }

    private static void AddMultiOrDispose<TFeature>(PlatformBuilder builder, TFeature feature)
        where TFeature : class
    {
        try
        {
            builder.AddMultiFeature(feature);
        }
        catch
        {
            (feature as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>Runs one registration; a failure becomes a diagnostic so the other sources still register.</summary>
    private static void TryRegister(PlatformBuilder builder, string what, Action register)
    {
        try
        {
            register();
        }
#pragma warning disable CA1031 // One unavailable source (missing API, blocked device) must not hide the others.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            builder.AddDiagnostic($"{what} not available: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
