using Helm.Core.Platform;
using Helm.Platform.Linux;
using Helm.Platform.MacOS;
using Helm.Platform.Windows;
using Helm.Sensors.Nvml;

namespace Helm.Platform;

/// <summary>Composition root: picks the backend for the running OS and adds cross-platform vendor extensions.</summary>
public static class HelmPlatform
{
    public static PlatformServices CreateServices()
    {
        var nvml = new NvmlExtension();
        if (OperatingSystem.IsWindows())
        {
            return PlatformBuilder.Build(new WindowsPlatform(), nvml);
        }

        if (OperatingSystem.IsLinux())
        {
            return PlatformBuilder.Build(new LinuxPlatform(), nvml);
        }

        if (OperatingSystem.IsMacOS())
        {
            return PlatformBuilder.Build(new MacOSPlatform());
        }

        return PlatformBuilder.Build(new UnsupportedPlatform());
    }

    private sealed class UnsupportedPlatform : IPlatformBackend
    {
        public string Name => "unsupported";

        public void Configure(PlatformBuilder builder) =>
            builder.AddDiagnostic($"No backend for {System.Runtime.InteropServices.RuntimeInformation.OSDescription}.");
    }
}
