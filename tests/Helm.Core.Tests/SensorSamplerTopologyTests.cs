using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorSamplerTopologyTests
{
    [Fact]
    public void Initialize_discovers_once_and_raises_catalog_changed_with_version_one()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;

        Assert.Same(SensorCatalog.Empty, sampler.Catalog);
        sampler.Initialize();
        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(1, provider.DiscoverCount);
        var catalog = Assert.Single(catalogs);
        Assert.Equal(1, catalog.Version);
        Assert.Same(catalog, sampler.Catalog);
    }

    [Fact]
    public void First_sample_initializes_implicitly()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);

        sampler.SampleOnce();

        Assert.Equal(1, provider.DiscoverCount);
        Assert.Equal(1, sampler.Catalog.Version);
    }

    [Fact]
    public void Topology_change_with_the_same_layout_rediscovers_and_resamples_without_a_new_catalog()
    {
        var time = new FakeTimeProvider();
        var changing = new FakeProvider("changing", Info("a", "x")) { Values = [1] };
        var other = new FakeProvider("other", Info("b", "y")) { Values = [42] };
        using var sampler = CreateSampler(time, changing, other);
        var sink = new RecordingSink();
        sampler.AddSink(sink);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;

        sampler.SampleOnce();
        changing.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        changing.Values = [2];
        time.SetSeconds(1);
        sampler.SampleOnce();

        // Only the changing provider is rediscovered, and sampled again in the same tick: no blank tick. The
        // value written in the change call (also 2) is discarded; the resample's value is published.
        Assert.Equal(2, sink.Count);
        Assert.Equal(2, sink.Last.Get("a/x"));
        Assert.Equal(42, sink.Last.Get("b/y"));
        Assert.Equal(2, changing.DiscoverCount);
        Assert.Equal(3, changing.SampleCount);
        Assert.Equal(1, other.DiscoverCount);
        Assert.Equal(2, other.SampleCount);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);

        // The declarations did not change, so the catalog, its version and every handle stay as they were.
        Assert.Equal(1, sink.Last.Catalog.Version);
        Assert.Equal(1, sampler.Catalog.Version);
        Assert.Equal([1], catalogs.Select(c => c.Version));
        Assert.Equal(1, sampler.GetStatistics().CatalogVersion);
    }

    [Fact]
    public void Topology_change_that_changes_the_layout_publishes_the_new_catalog_in_the_same_tick()
    {
        var time = new FakeTimeProvider();
        var changing = new FakeProvider("changing", Info("a", "x")) { ValueOf = static s => s.Key == "x" ? 1 : 2 };
        var other = new FakeProvider("other", Info("b", "y")) { Values = [42] };
        using var sampler = CreateSampler(time, changing, other);
        var sink = new RecordingSink();
        sampler.AddSink(sink);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;

        sampler.SampleOnce();
        changing.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        changing.Sensors = [Info("a", "x"), Info("a", "added")];
        time.SetSeconds(1);
        sampler.SampleOnce();

        Assert.Equal(2, sink.Last.Catalog.Version);
        Assert.Same(sampler.Catalog, sink.Last.Catalog);
        Assert.Equal([1, 2], catalogs.Select(c => c.Version));
        Assert.Equal(2, sampler.GetStatistics().CatalogVersion);
        Assert.Equal(1, sink.Last.Get("a/x"));
        Assert.Equal(2, sink.Last.Get("a/added"));
        Assert.Equal(42, sink.Last.Get("b/y"));
        Assert.Equal(1, other.DiscoverCount);
    }

    [Fact]
    public void Values_written_earlier_in_the_tick_by_other_providers_survive_a_layout_change()
    {
        var time = new FakeTimeProvider();
        var tick = 0;
        var first = new FakeProvider("first", Info("b", "y")) { ValueOf = _ => tick * 10 };
        var changing = new FakeProvider("changing", Info("a", "x")) { ValueOf = static s => s.Key == "x" ? 1 : 5 };
        using var sampler = CreateSampler(time, first, changing);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        tick = 1;
        changing.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        changing.Sensors = [Info("a", "new"), Info("a", "x")];
        time.SetSeconds(1);
        sampler.SampleOnce();

        Assert.Equal(2, sink.Last.Catalog.Version);
        Assert.Equal(10, sink.Last.Get("b/y"));
        Assert.Equal(1, sink.Last.Get("a/x"));
        Assert.Equal(5, sink.Last.Get("a/new"));
        Assert.Equal(2, first.SampleCount);
    }

    [Fact]
    public void Values_of_unchanged_sensors_survive_a_topology_change_that_moves_their_slot()
    {
        var time = new FakeTimeProvider();
        var changing = new FakeProvider("changing", Info("a", "x"))
        {
            ValueOf = static s => s.Key == "new" ? 5 : 1,
        };
        changing.OnDiscover = static (self, _) =>
        {
            // From the second discovery on, a new device appears before the existing one.
            if (self.DiscoverCount == 1)
            {
                self.Sensors = [Info("a", "new"), Info("a", "x")];
            }
        };
        var slow = new FakeProvider("slow", Info("b", "y"))
        {
            MinimumInterval = TimeSpan.FromSeconds(10),
            Values = [42],
        };
        using var sampler = CreateSampler(time, changing, slow);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        changing.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        time.SetSeconds(1);
        sampler.SampleOnce();

        // Already the change tick publishes the new layout, with the throttled provider's value moved along.
        Assert.Equal(1, slow.SampleCount);
        var changeFrame = sink.Last;
        Assert.Equal(2, changeFrame.Catalog.Version);
        Assert.Equal(["a/new", "a/x", "b/y"], changeFrame.Catalog.Sensors.Select(s => s.Id.Value));
        Assert.Equal(42, changeFrame.Get("b/y"));
        Assert.Equal(5, changeFrame.Get("a/new"));
        Assert.Equal(1, changeFrame.Get("a/x"));

        time.SetSeconds(2);
        sampler.SampleOnce();

        Assert.Equal(1, slow.SampleCount);
        var frame = sink.Last;
        Assert.Equal(2, frame.Catalog.Version);
        Assert.Equal(42, frame.Get("b/y"));
        Assert.Equal(5, frame.Get("a/new"));
        Assert.Equal(1, frame.Get("a/x"));
        // A topology change keeps the provider's timing: devices that stayed keep valid rates.
        Assert.False(changing.LastContext.IsFirstSample);
        Assert.Equal(TimeSpan.FromSeconds(1), changing.LastContext.Elapsed);
    }

    [Fact]
    public void Removed_sensors_disappear_from_the_catalog_after_a_topology_change()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"), Info("p", "y")) { Values = [1, 2] };
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        using var sampler = CreateSampler(time, provider);

        sampler.SampleOnce();
        provider.Sensors = [Info("p", "y")];
        provider.Values = [2];
        time.SetSeconds(1);
        sampler.SampleOnce();

        Assert.Equal(["p/y"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
        Assert.False(sampler.Catalog.TryGetSensor(Id("p/x"), out _));
        Assert.Equal(1, sampler.GetProviderStatuses()[0].SensorCount);
    }

    [Fact]
    public void Components_from_several_providers_merge_first_kind_name_parent_win_and_properties_merge()
    {
        var time = new FakeTimeProvider();
        var gpu = new ComponentId("gpu/pci-0000:01:00.0");
        var vendor = new FakeProvider("vendor", Info(gpu.Value, "temperature", SensorKind.Temperature));
        vendor.Components.Add(new ComponentInfo(gpu, ComponentKind.Gpu, "Vendor name", ComponentIds.System,
            new Dictionary<string, string> { ["model"] = "vendor-model", ["driver"] = "555.1" }));
        var generic = new FakeProvider("generic", Info(gpu.Value, "utilization"));
        generic.Components.Add(new ComponentInfo(gpu, ComponentKind.Other, "Generic name", null,
            new Dictionary<string, string> { ["model"] = "generic-model", ["vendor"] = "NVIDIA" }));
        using var sampler = CreateSampler(time, vendor, generic);

        sampler.Initialize();

        // The undeclared parent "system" gets a placeholder; the GPU itself is one merged component.
        Assert.Equal(2, sampler.Catalog.Components.Count);
        Assert.True(sampler.Catalog.TryGetComponent(ComponentIds.System, out var system));
        Assert.Equal(ComponentKind.System, system.Kind);
        Assert.True(sampler.Catalog.TryGetComponent(gpu, out var component));
        Assert.Equal(ComponentKind.Gpu, component.Kind);
        Assert.Equal("Vendor name", component.Name);
        Assert.Equal(ComponentIds.System, component.Parent);
        Assert.Equal(3, component.Properties.Count);
        Assert.Equal("vendor-model", component.Properties["model"]);
        Assert.Equal("555.1", component.Properties["driver"]);
        Assert.Equal("NVIDIA", component.Properties["vendor"]);
        Assert.Equal(2, sampler.Catalog.GetSensors(gpu).Count);
    }

    [Fact]
    public void Reference_declaration_yields_to_a_later_full_declaration()
    {
        var time = new FakeTimeProvider();
        var cpu = ComponentIds.CpuPackage(0);
        var hwmon = new FakeProvider("hwmon", Info(cpu.Value, "temp/tctl", SensorKind.Temperature));
        hwmon.Components.Add(new ComponentInfo(cpu, ComponentKind.Other, "k10temp", null,
            new Dictionary<string, string> { ["chip"] = "k10temp" }) { IsReference = true });
        var standard = new FakeProvider("cpu", Info(cpu.Value, "core/0/utilization"));
        standard.Components.Add(new ComponentInfo(cpu, ComponentKind.CpuPackage, "Ryzen", ComponentIds.Cpu));
        using var sampler = CreateSampler(time, hwmon, standard);

        sampler.Initialize();

        Assert.True(sampler.Catalog.TryGetComponent(cpu, out var component));
        Assert.Equal(ComponentKind.CpuPackage, component.Kind);
        Assert.Equal("Ryzen", component.Name);
        Assert.Equal(ComponentIds.Cpu, component.Parent);
        Assert.Equal("k10temp", component.Properties["chip"]);
    }

    [Fact]
    public void Reference_declaration_alone_describes_the_component()
    {
        var time = new FakeTimeProvider();
        var memory = ComponentIds.Memory;
        var psi = new FakeProvider("psi", Info(memory.Value, "pressure/some", SensorKind.Pressure));
        psi.Components.Add(new ComponentInfo(memory, ComponentKind.Memory, "Memory", ComponentIds.System)
            { IsReference = true });
        using var sampler = CreateSampler(time, psi);

        sampler.Initialize();

        Assert.True(sampler.Catalog.TryGetComponent(memory, out var component));
        Assert.Equal(ComponentKind.Memory, component.Kind);
        Assert.Equal("Memory", component.Name);
    }

    [Fact]
    public void Component_declared_without_properties_first_still_merges_later_properties()
    {
        var time = new FakeTimeProvider();
        var id = new ComponentId("thing/a");
        var provider = new FakeProvider("p");
        provider.Components.Add(new ComponentInfo(id, ComponentKind.Other, "First"));
        provider.Components.Add(new ComponentInfo(id, ComponentKind.Mainboard, "Second", null,
            new Dictionary<string, string> { ["vendor"] = "x" }));
        using var sampler = CreateSampler(time, provider);

        sampler.Initialize();

        var component = Assert.Single(sampler.Catalog.Components);
        Assert.Equal("First", component.Name);
        Assert.Equal(ComponentKind.Other, component.Kind);
        Assert.Equal("x", component.Properties["vendor"]);
    }

    [Fact]
    public void Component_properties_are_a_copy_of_what_the_provider_declared()
    {
        var time = new FakeTimeProvider();
        var properties = new Dictionary<string, string> { ["model"] = "a" };
        var provider = new FakeProvider("p");
        provider.Components.Add(new ComponentInfo(new ComponentId("thing/a"), ComponentKind.Other, "A", null,
            properties));
        using var sampler = CreateSampler(time, provider);

        sampler.Initialize();
        properties["model"] = "changed";

        Assert.Equal("a", sampler.Catalog.Components[0].Properties["model"]);
    }

    [Fact]
    public void Sensor_on_an_undeclared_component_gets_an_other_placeholder()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("orphan/key", "x"));
        using var sampler = CreateSampler(time, provider);

        sampler.Initialize();

        Assert.True(sampler.Catalog.TryGetComponent(new ComponentId("orphan/key"), out var component));
        Assert.Equal(ComponentKind.Other, component.Kind);
        Assert.Equal("orphan/key", component.Name);
        Assert.Null(component.Parent);
        Assert.Empty(component.Properties);
    }

    /// <summary>
    /// The standard providers parent their components to <see cref="ComponentIds.System"/>, but nothing declares
    /// that component. The sampler adds placeholders for undeclared sensor components; parents are left dangling.
    /// </summary>
    [Fact]
    public void Sampler_adds_placeholder_for_undeclared_parent_component()
    {
        var time = new FakeTimeProvider();
        var memory = new MemorySensorProvider(new FakeMemorySource(MemoryFields.Total | MemoryFields.Available));
        using var sampler = CreateSampler(time, memory);

        sampler.Initialize();

        var catalog = sampler.Catalog;
        var dangling = catalog.Components
            .Where(c => c.Parent is { } parent && !catalog.TryGetComponent(parent, out _))
            .Select(c => $"{c.Id} -> {c.Parent}")
            .ToArray();
        Assert.Empty(dangling);
    }
}
