using System.Runtime.Versioning;
using Helm.Core.Platform;

namespace Helm.Sensors.Nvml;

/// <summary>
/// Adds NVIDIA GPU sensors through NVML on any platform where the driver ships it (Windows, Linux).
/// Registered as a backend extension, so platform backends do not depend on it.
/// </summary>
public sealed class NvmlExtension : IPlatformBackend
{
    /// <summary>Diagnostic recorded when no NVML library could be loaded.</summary>
    internal const string NotFoundDiagnostic = "NVML not found: no NVIDIA driver";

    /// <summary>
    /// The NVML module. Switching it off stops all NVML calls at once, but the driver library and the memory its
    /// first initialization took (~14 MiB) stay until HELM restarts: NVML cannot be unloaded.
    /// </summary>
    public static ModuleInfo Module { get; } = new("nvml", "NVIDIA GPUs (NVML)",
        "Load, memory, temperature, power, clocks and fan of NVIDIA GPUs, from the NVIDIA driver.",
        RequiresRestartToUnload: true, Cost: "~14 MiB memory once loaded");

    private readonly IReadOnlyList<string>? _candidates;

    public NvmlExtension()
    {
    }

    /// <summary>Uses <paramref name="candidates"/> instead of the platform's library locations (tests).</summary>
    internal NvmlExtension(IReadOnlyList<string> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        _candidates = candidates;
    }

    public string Name => "nvml";

    public void Configure(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return; // NVIDIA ships NVML for Windows and Linux only.
        }

        ConfigureLibrary(builder);
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    private void ConfigureLibrary(PlatformBuilder builder)
    {
        var candidates = _candidates ?? NvmlApi.DefaultCandidates();
        Configure(builder, () =>
        {
            var api = NvmlApi.TryLoad(candidates, out var error);
            return (api, error);
        });
    }

    /// <summary>Registers the providers for the library <paramref name="load"/> returns (tests inject it).</summary>
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    internal static void Configure(PlatformBuilder builder, Func<(NvmlApi? Api, string? Error)> load)
    {
        NvmlApi? api;
        string? error;
        try
        {
            (api, error) = load();
        }
#pragma warning disable CA1031 // IPlatformBackend.Configure must not throw; an unloadable library is "not available".
        catch (Exception ex)
#pragma warning restore CA1031
        {
            builder.AddDiagnostic($"NVML could not be loaded: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (api is null)
        {
            builder.AddDiagnostic(error is null ? NotFoundDiagnostic : $"{NotFoundDiagnostic} ({error})");
            return;
        }

        // nvmlInit runs when providers are created, not here: building the services stays cheap, and every
        // provider instance owns exactly one NVML reference that its Dispose releases. Measured cost (RTX 4090,
        // driver 591.86, Native AOT): the first nvmlInit_v2 adds ~14 MiB private bytes, ~16 MiB working set and 12
        // modules, also with NVML_INIT_FLAG_NO_GPUS; nvmlShutdown and unloading return none of it. A failing init is thrown so
        // PlatformServices.CreateSensorProviders records it as a diagnostic; the slow companion stays silent then,
        // so the same failure is not reported twice.
        builder.AddModule(Module,
            () => NvmlSensorProvider.TryCreate(api, NvmlSensorSet.Fast, out var initError) ??
                throw new InvalidOperationException($"NVML could not initialize ({api.Source}): {initError}"),
            () => NvmlSensorProvider.TryCreate(api, NvmlSensorSet.Slow, out _));
    }
}
