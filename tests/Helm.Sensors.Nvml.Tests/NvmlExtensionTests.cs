using Helm.Core.Platform;

namespace Helm.Sensors.Nvml.Tests;

public sealed class NvmlExtensionTests
{
    [NvidiaFact]
    public void Missing_library_adds_diagnostic_and_registers_nothing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "helm-" + Guid.NewGuid().ToString("N"),
            OperatingSystem.IsWindows() ? "nvml.dll" : "libnvidia-ml.so.1");
        using var services = PlatformBuilder.Build(new EmptyBackend(), new NvmlExtension([missing]));

        Assert.Empty(services.CreateSensorProviders());
        Assert.Contains(NvmlExtension.NotFoundDiagnostic, services.Diagnostics);
    }

    private sealed class EmptyBackend : IPlatformBackend
    {
        public string Name => "empty";

        public void Configure(PlatformBuilder builder)
        {
        }
    }
}
