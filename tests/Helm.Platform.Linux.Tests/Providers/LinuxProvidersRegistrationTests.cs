using Helm.Core.Platform;
using Helm.Core.Sensors;

namespace Helm.Platform.Linux.Tests.Providers;

public sealed class LinuxProvidersRegistrationTests
{
    private static readonly string[] Hotpluggable =
        ["linux.hwmon", "linux.hwmon.storage", "linux.power_supply", "linux.drm"];

    [Fact]
    public void Laptop_registers_every_hotpluggable_provider_and_reports_missing_psi()
    {
        using var services = PlatformBuilder.Build(new ProvidersOnlyBackend(Fixtures.Options("laptop")));
        var providers = services.CreateSensorProviders();
        try
        {
            Assert.Equal(Hotpluggable, providers.Select(p => p.Name));
            var diagnostic = Assert.Single(services.Diagnostics);
            Assert.StartsWith("Linux PSI:", diagnostic, StringComparison.Ordinal);
        }
        finally
        {
            Dispose(providers);
        }
    }

    [Fact]
    public void Desktop_registers_hwmon_psi_battery_and_drm()
    {
        using var services = PlatformBuilder.Build(new ProvidersOnlyBackend(Fixtures.Options("desktop")));
        var providers = services.CreateSensorProviders();
        try
        {
            Assert.Equal(["linux.hwmon", "linux.hwmon.storage", "linux.psi", "linux.power_supply", "linux.drm"],
                providers.Select(p => p.Name));
            Assert.Empty(services.Diagnostics);
        }
        finally
        {
            Dispose(providers);
        }
    }

    [Fact]
    public void Empty_machine_registers_the_hotpluggable_providers_with_nothing_to_read_and_says_why()
    {
        using var tree = new TempTree();
        using var services = PlatformBuilder.Build(new ProvidersOnlyBackend(tree.Options));
        using var sampler = new SensorSampler(services.CreateSensorProviders(),
            timeProvider: new ManualTimeProvider());
        sampler.SampleOnce();

        var statuses = sampler.GetProviderStatuses();
        Assert.Equal(Hotpluggable, statuses.Select(s => s.Name));
        Assert.All(statuses, s => Assert.Equal(0, s.SensorCount));
        Assert.All(statuses, s => Assert.Equal(ProviderState.Active, s.State));
        Assert.Contains(statuses[0].Diagnostics, d => d.StartsWith("No hardware monitoring chips", StringComparison.Ordinal));
        var diagnostic = Assert.Single(services.Diagnostics);
        Assert.StartsWith("Linux PSI:", diagnostic, StringComparison.Ordinal);
    }

    private static void Dispose(IEnumerable<IDisposable> providers)
    {
        foreach (var provider in providers)
        {
            provider.Dispose();
        }
    }
}
