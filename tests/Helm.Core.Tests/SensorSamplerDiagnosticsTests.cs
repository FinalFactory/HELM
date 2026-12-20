using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

/// <summary><see cref="ISensorRegistrar.AddDiagnostic"/>: why a provider offers less than it could.</summary>
public sealed class SensorSamplerDiagnosticsTests
{
    [Fact]
    public void Diagnostics_from_discovery_appear_in_the_provider_status()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("hwmon", Info("cpu/0", "temp/tctl", SensorKind.Temperature))
        {
            OnDiscover = static (_, registrar) =>
            {
                registrar.AddDiagnostic("fan3_input reads EIO");
                registrar.AddDiagnostic("energy counters need root");
            },
        };
        var quiet = new FakeProvider("quiet", Info("q", "x"));
        using var sampler = CreateSampler(time, provider, quiet);

        sampler.SampleOnce();

        var statuses = sampler.GetProviderStatuses();
        Assert.Equal(["fan3_input reads EIO", "energy counters need root"], statuses[0].Diagnostics);
        Assert.Equal(ProviderState.Active, statuses[0].State);
        Assert.Null(statuses[0].LastError);
        Assert.Equal(1, statuses[0].SensorCount);
        Assert.Empty(statuses[1].Diagnostics);
    }

    [Fact]
    public void Diagnostics_are_replaced_on_rediscovery_without_a_new_catalog()
    {
        var time = new FakeTimeProvider();
        var message = "no permission for energy counters";
        var provider = new FakeProvider("rapl", Info("cpu/0", "power", SensorKind.Power))
        {
            OnDiscover = (_, registrar) =>
            {
                if (message is not null)
                {
                    registrar.AddDiagnostic(message);
                }
            },
        };
        using var sampler = CreateSampler(time, provider);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;

        sampler.SampleOnce();
        Assert.Equal(["no permission for energy counters"], sampler.GetProviderStatuses()[0].Diagnostics);

        message = "package 1 counter missing";
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        Assert.Equal(["package 1 counter missing"], sampler.GetProviderStatuses()[0].Diagnostics);

        message = null;
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        Assert.Empty(sampler.GetProviderStatuses()[0].Diagnostics);

        // Diagnostics are not part of the layout: no catalog rebuild for them.
        Assert.Single(catalogs);
        Assert.Equal(1, sampler.Catalog.Version);
    }

    [Fact]
    public void Diagnostics_are_dropped_when_discovery_throws()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("broken", Info("b", "x"))
        {
            OnDiscover = static (self, registrar) =>
            {
                registrar.AddDiagnostic("partial");
                if (self.DiscoverCount > 1)
                {
                    throw new InvalidOperationException("gone");
                }
            },
        };
        using var sampler = CreateSampler(time, new SensorSamplerOptions { FaultRetryDelay = TimeSpan.FromSeconds(1) },
            provider);

        sampler.SampleOnce();
        Assert.Equal(["partial"], sampler.GetProviderStatuses()[0].Diagnostics);

        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, status.State);
        Assert.Equal("InvalidOperationException: gone", status.LastError);
        Assert.Empty(status.Diagnostics);
    }

    [Fact]
    public void Add_diagnostic_after_discovery_throws()
    {
        var time = new FakeTimeProvider();
        Exception? caught = null;
        var provider = new FakeProvider("keeper", Info("keeper", "x"))
        {
            OnSample = (self, _, in _) =>
            {
                caught = Record.Exception(() => self.LastRegistrar!.AddDiagnostic("too late"));
                return SampleStatus.Ok;
            },
        };
        using var sampler = CreateSampler(time, provider);

        sampler.SampleOnce();

        Assert.IsType<InvalidOperationException>(caught);
        Assert.Empty(sampler.GetProviderStatuses()[0].Diagnostics);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Empty_diagnostic_is_rejected_and_faults_the_provider(string message)
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"))
        {
            OnDiscover = (_, registrar) => registrar.AddDiagnostic(message),
        };
        using var sampler = CreateSampler(time, provider);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, status.State);
        Assert.StartsWith("ArgumentException", status.LastError, StringComparison.Ordinal);
    }
}
