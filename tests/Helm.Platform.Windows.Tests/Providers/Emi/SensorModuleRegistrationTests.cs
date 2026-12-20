using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.Windows.Providers.D3dkmt;
using Helm.Platform.Windows.Providers.Emi;

namespace Helm.Platform.Windows.Tests.Providers.Emi;

/// <summary>The EMI and D3DKMT sensor modules are registered from <see cref="WindowsProviders"/> when they work here.</summary>
[SupportedOSPlatform("windows")]
public class SensorModuleRegistrationTests
{
    [WindowsFact]
    public void Emi_and_d3dkmt_modules_are_registered_with_names()
    {
        using var services = PlatformBuilder.Build(new Backend());
        var modules = services.Modules.ToDictionary(static m => m.Id);
        var providers = services.CreateSensorProviders();
        try
        {
            var names = providers.Select(static p => p.Name).ToArray();
            Assert.Equal(EnergyMeterProvider.Probe() is null, modules.ContainsKey("windows.emi"));
            Assert.Equal(GpuPerfDataProvider.Probe() is null, modules.ContainsKey("windows.gpu.sensors"));

            if (modules.TryGetValue("windows.emi", out var emi))
            {
                Assert.Equal("CPU power (Energy Meter Interface)", emi.Name);
                Assert.True(emi.DefaultEnabled);
                Assert.Contains("windows.emi", names);
            }

            if (modules.TryGetValue("windows.gpu.sensors", out var gpuSensors))
            {
                Assert.Equal("GPU temperature and fan (Windows)", gpuSensors.Name);
                Assert.Contains("windows.gpu.sensors", names);
            }
        }
        finally
        {
            foreach (var provider in providers)
            {
                provider.Dispose();
            }
        }
    }

    private sealed class Backend : IPlatformBackend
    {
        public string Name => "windows-sensor-modules";

        public void Configure(PlatformBuilder builder) => WindowsProviders.Register(builder);
    }
}
