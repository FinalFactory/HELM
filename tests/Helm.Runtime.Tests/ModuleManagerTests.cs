using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;
using Helm.Runtime.Tests.Fakes;

namespace Helm.Runtime.Tests;

public sealed class ModuleManagerTests : IDisposable
{
    private readonly List<FakeProvider> _created = [];
    private readonly PlatformServices _services;
    private readonly SensorSampler _sampler;
    private readonly ModuleManager _manager;
    private readonly ModuleSettings _settings = new();

    public ModuleManagerTests()
    {
        _services = new FakeBackend(builder => builder
            .AddModule(new ModuleInfo("vendor", "Vendor GPUs", "Native library.", RequiresRestartToUnload: true),
                () => Create("vendor", "vendor", "load"))
            .AddModule(new ModuleInfo("board", "Board", "Two providers.", DefaultEnabled: true),
                () => Create("board.a", "board/a", "x"), () => Create("board.b", "board/b", "y"))
            .AddModule(new ModuleInfo("optional", "Optional", "Off by default.", DefaultEnabled: false),
                () => Create("optional", "opt/0", "z"))
            .AddModule(new ModuleInfo("absent", "Absent", "Not on this machine.", RequiresRestartToUnload: true),
                () => null)).Build();
        _sampler = new SensorSampler([], null, new FakeTimeProvider());
        _manager = new ModuleManager(_services, _sampler);
    }

    public void Dispose()
    {
        _sampler.Dispose();
        _services.Dispose();
    }

    private FakeProvider Create(string name, string component, string key)
    {
        var provider = new FakeProvider(name, component, key);
        _created.Add(provider);
        return provider;
    }

    private FakeProvider Provider(string name) => _created.Last(p => p.Name == name);

    private ModuleState State(string id) => _manager.Modules.Single(m => m.Info.Id == id);

    [Fact]
    public void Initial_apply_loads_default_modules_in_provider_order()
    {
        var result = _manager.Apply(_settings);
        _sampler.SampleOnce();

        Assert.False(result.RestartRecommended);
        Assert.Equal(["vendor/load", "board/a/x", "board/b/y"],
            _sampler.Catalog.Sensors.Select(s => s.Id.Value));
        Assert.Equal(["vendor", "board", "optional", "absent"], _manager.Modules.Select(m => m.Info.Id));
        Assert.True(State("vendor").Loaded);
        Assert.Equal(["board.a", "board.b"], State("board").ProviderNames);
        Assert.False(State("optional").Enabled);
        Assert.False(State("optional").Loaded);
        Assert.True(State("absent").Enabled);
        Assert.False(State("absent").Loaded);
    }

    [Fact]
    public void Switching_on_reaches_the_sampler_at_the_next_tick_and_persists()
    {
        _manager.Apply(_settings);
        _sampler.SampleOnce();

        var result = _manager.Apply(new Dictionary<string, bool> { ["optional"] = true }, _settings);
        _sampler.SampleOnce();

        Assert.False(result.RestartRecommended);
        Assert.Contains(result.Messages, m => m.Contains("Optional: switched on", StringComparison.Ordinal));
        Assert.True(_settings.Enabled["optional"]);
        Assert.True(_sampler.Catalog.TryGetSensor(new SensorId("opt/0/z"), out _));
        Assert.Equal(1, Provider("optional").SampleCount);
        Assert.True(State("optional").Loaded);
    }

    [Fact]
    public void Switching_off_removes_and_disposes_its_providers_and_keeps_the_others()
    {
        _manager.Apply(_settings);
        _sampler.SampleOnce();
        var vendor = Provider("vendor");

        var result = _manager.Apply(new Dictionary<string, bool> { ["board"] = false }, _settings);
        _sampler.SampleOnce();

        Assert.False(result.RestartRecommended);
        Assert.Equal(["vendor/load"], _sampler.Catalog.Sensors.Select(s => s.Id.Value));
        Assert.Equal(1, Provider("board.a").DisposeCount);
        Assert.Equal(1, Provider("board.b").DisposeCount);
        Assert.Same(vendor, Provider("vendor"));
        Assert.Equal(0, vendor.DisposeCount);
        Assert.Equal(2, vendor.SampleCount);
        Assert.False(State("board").Loaded);
        Assert.Empty(State("board").ProviderNames);
        Assert.False(_settings.Enabled["board"]);
    }

    [Fact]
    public void Switching_off_a_loaded_native_module_recommends_a_restart()
    {
        _manager.Apply(_settings);

        var result = _manager.Apply(new Dictionary<string, bool> { ["vendor"] = false }, _settings);

        Assert.True(result.RestartRecommended);
        Assert.Contains(result.Messages, m => m.Contains("restarts", StringComparison.Ordinal));
        Assert.True(State("vendor").RestartPending);
        Assert.False(State("vendor").Loaded);
    }

    [Fact]
    public void Switching_a_native_module_back_on_clears_the_restart_and_loads_fresh_providers()
    {
        _manager.Apply(_settings);
        _sampler.SampleOnce();
        var first = Provider("vendor");
        _manager.Apply(new Dictionary<string, bool> { ["vendor"] = false }, _settings);
        _sampler.SampleOnce();

        var result = _manager.Apply(new Dictionary<string, bool> { ["vendor"] = true }, _settings);
        _sampler.SampleOnce();

        Assert.False(result.RestartRecommended);
        Assert.False(State("vendor").RestartPending);
        Assert.NotSame(first, Provider("vendor"));
        Assert.Equal(1, first.DisposeCount);
        Assert.True(_sampler.Catalog.TryGetSensor(new SensorId("vendor/load"), out _));
    }

    [Fact]
    public void A_native_module_that_never_loaded_needs_no_restart()
    {
        // "absent" is native but its factory found nothing, so nothing stays in memory.
        _manager.Apply(_settings);

        var result = _manager.Apply(new Dictionary<string, bool> { ["absent"] = false }, _settings);

        Assert.False(result.RestartRecommended);
        Assert.False(State("absent").RestartPending);
    }

    [Fact]
    public void A_native_module_switched_off_before_it_ever_loaded_needs_no_restart()
    {
        _settings.Enabled["vendor"] = false;
        _manager.Apply(_settings);

        Assert.False(State("vendor").RestartPending);
        Assert.DoesNotContain(_created, p => p.Name == "vendor");
    }

    [Fact]
    public void Unknown_module_ids_are_kept_and_reported()
    {
        _manager.Apply(_settings);

        var result = _manager.Apply(new Dictionary<string, bool> { ["macos.smc"] = false }, _settings);

        Assert.False(_settings.Enabled["macos.smc"]);
        Assert.Contains(result.Messages, m => m.Contains("macos.smc", StringComparison.Ordinal));
    }

    [Fact]
    public void Applying_unchanged_settings_creates_nothing_new()
    {
        _manager.Apply(_settings);
        _sampler.SampleOnce();
        var count = _created.Count;
        var version = _sampler.Catalog.Version;

        var result = _manager.Apply(_settings);
        _sampler.SampleOnce();

        Assert.Empty(result.Messages);
        Assert.Equal(count, _created.Count);
        Assert.Equal(version, _sampler.Catalog.Version);
    }

    [Fact]
    public void Switching_on_and_off_before_a_tick_leaks_no_provider()
    {
        _manager.Apply(_settings);
        _sampler.SampleOnce();

        _manager.Apply(new Dictionary<string, bool> { ["optional"] = true }, _settings);
        var optional = Provider("optional");
        _manager.Apply(new Dictionary<string, bool> { ["optional"] = false }, _settings);
        _sampler.SampleOnce();

        Assert.Equal(1, optional.DisposeCount);
        Assert.Equal(0, optional.SampleCount);
        Assert.False(_sampler.Catalog.TryGetSensor(new SensorId("opt/0/z"), out _));
    }
}
