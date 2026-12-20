using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class ModuleTests
{
    [Fact]
    public void Modules_list_extensions_then_backend_then_standard_modules()
    {
        using var services = PlatformBuilder.Build(
            new Backend("test", b => b
                .AddFeature<IMemorySource>(new FakeMemorySource(MemoryFields.Total))
                .AddModule(new ModuleInfo("test.gpu", "GPU", "Test GPU."), () => new FakeProvider("gpu"))),
            new Backend("vendor", b => b.AddModule(
                new ModuleInfo("vendor.lib", "Vendor", "Vendor library.", RequiresRestartToUnload: true),
                () => new FakeProvider("vendor"))));

        Assert.Equal(["vendor.lib", "test.gpu", ModuleInfo.StandardIds.Memory], services.Modules.Select(m => m.Id));
        Assert.True(services.Modules[0].RequiresRestartToUnload);
    }

    [Fact]
    public void Duplicate_and_standard_module_ids_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => PlatformBuilder.Build(new Backend("test", b => b
            .AddModule(new ModuleInfo("a", "A", "A."))
            .AddModule(new ModuleInfo("a", "A again", "A.")))));
        Assert.Throws<InvalidOperationException>(() => PlatformBuilder.Build(new Backend("test", b => b
            .AddModule(new ModuleInfo(ModuleInfo.StandardIds.Cpu, "Fake CPU", "Clashes.")))));
    }

    [Fact]
    public void Each_load_creates_fresh_providers_and_disabled_modules_are_skipped()
    {
        var created = 0;
        using var services = PlatformBuilder.Build(new Backend("test", b => b
            .AddModule(new ModuleInfo("on", "On", "On."), () => new FakeProvider("on" + ++created))
            .AddModule(new ModuleInfo("off", "Off", "Off.", DefaultEnabled: false), () => new FakeProvider("off"))));

        var first = services.CreateModuleProviders("on");
        var second = services.CreateModuleProviders("on");
        Assert.NotSame(first[0], second[0]);

        Assert.Equal(["on3"], services.CreateSensorProviders().Select(p => p.Name));
        Assert.Equal(["on4", "off"], services.CreateSensorProviders(_ => true).Select(p => p.Name));
        Assert.Throws<ArgumentException>(() => services.CreateModuleProviders("missing"));
    }

    [Fact]
    public void Failing_module_factory_is_a_diagnostic_named_after_the_module_and_reported_once()
    {
        using var services = PlatformBuilder.Build(new Backend("test", b => b
            .AddModule(new ModuleInfo("broken", "Broken library", "Fails."),
                () => throw new DllNotFoundException("gone"))));

        Assert.Empty(services.CreateModuleProviders("broken"));
        Assert.Empty(services.CreateModuleProviders("broken"));

        Assert.Equal("Broken library: could not start: DllNotFoundException: gone", Assert.Single(services.Diagnostics));
    }

    [Fact]
    public void Set_providers_adds_and_removes_providers_at_the_next_tick_and_disposes_removed_ones()
    {
        var time = new FakeTimeProvider();
        var a = new FakeProvider("a", Info("a", "x"));
        var b = new FakeProvider("b", Info("b", "y"));
        a.Values[0] = 1;
        b.Values[0] = 2;
        using var sampler = new SensorSampler([a], timeProvider: time);
        sampler.SampleOnce();
        Assert.Equal(1, sampler.Catalog.Version);

        sampler.SetProviders([b, a]);
        Assert.Equal(1, sampler.Catalog.Version); // nothing happens before the next tick
        time.Advance(TimeSpan.FromSeconds(1));
        sampler.SampleOnce();

        Assert.Equal(["b/y", "a/x"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
        Assert.Equal(1, a.DiscoverCount); // kept provider keeps its state
        Assert.Equal(1, b.DiscoverCount);
        Assert.Equal(["b", "a"], sampler.GetProviderStatuses().Select(s => s.Name));

        sampler.SetProviders([b]);
        time.Advance(TimeSpan.FromSeconds(1));
        sampler.SampleOnce();

        Assert.Equal(1, a.DisposeCount);
        Assert.Equal(0, b.DisposeCount);
        Assert.Equal(["b/y"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
    }

    [Fact]
    public void Superseded_pending_list_disposes_providers_that_never_became_active()
    {
        var a = new FakeProvider("a");
        var never = new FakeProvider("never");
        using var sampler = new SensorSampler([a], timeProvider: new FakeTimeProvider());

        sampler.SetProviders([a, never]);
        sampler.SetProviders([a]);
        sampler.SampleOnce();

        Assert.Equal(1, never.DisposeCount);
        Assert.Equal(0, a.DisposeCount);
    }

    [Fact]
    public void Set_providers_before_initialization_replaces_the_list_without_double_discovery()
    {
        var a = new FakeProvider("a", Info("a", "x"));
        var b = new FakeProvider("b", Info("b", "y"));
        using var sampler = new SensorSampler([a], timeProvider: new FakeTimeProvider());

        sampler.SetProviders([b]);
        sampler.SampleOnce();

        Assert.Equal(0, a.DiscoverCount);
        Assert.Equal(1, a.DisposeCount);
        Assert.Equal(1, b.DiscoverCount);
        Assert.Equal(["b/y"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
    }

    [Fact]
    public void Set_providers_rejects_duplicates_and_disposing_the_sampler_disposes_pending_providers()
    {
        var a = new FakeProvider("a");
        var pending = new FakeProvider("pending");
        var sampler = new SensorSampler([a], timeProvider: new FakeTimeProvider());
        Assert.Throws<ArgumentException>(() => sampler.SetProviders([a, a]));

        sampler.SetProviders([a, pending]);
        sampler.Dispose();

        Assert.Equal(1, a.DisposeCount);
        Assert.Equal(1, pending.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => sampler.SetProviders([]));
    }

    private sealed class Backend(string name, Action<PlatformBuilder> configure) : IPlatformBackend
    {
        public string Name => name;

        public void Configure(PlatformBuilder builder) => configure(builder);
    }
}
