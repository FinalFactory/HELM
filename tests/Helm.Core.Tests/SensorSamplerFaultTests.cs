using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorSamplerFaultTests
{
    private static readonly SensorSamplerOptions Options = new()
    {
        MaxConsecutiveFailures = 3,
        FaultRetryDelay = TimeSpan.FromSeconds(10),
    };

    [Fact]
    public void Failed_status_marks_provider_failing_and_discards_written_values()
    {
        var time = new FakeTimeProvider();
        var broken = new FakeProvider("broken", Info("broken", "x")) { Values = [5], Status = SampleStatus.Failed };
        var healthy = new FakeProvider("healthy", Info("healthy", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, Options, broken, healthy);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        Assert.True(double.IsNaN(sink.Last.Get("broken/x")));
        Assert.Equal(7, sink.Last.Get("healthy/x"));
        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Failing, status.State);
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.Equal("The provider reported that nothing could be read.", status.LastError);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[1].State);
    }

    [Fact]
    public void Exception_in_sample_is_treated_as_failure_with_the_message()
    {
        var time = new FakeTimeProvider();
        var broken = new FakeProvider("broken", Info("broken", "x"))
        {
            SampleException = new InvalidOperationException("boom"),
        };
        var healthy = new FakeProvider("healthy", Info("healthy", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, Options, broken, healthy);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Failing, status.State);
        Assert.Equal("InvalidOperationException: boom", status.LastError);
        Assert.True(double.IsNaN(sink.Last.Get("broken/x")));
        Assert.Equal(7, sink.Last.Get("healthy/x"));
    }

    [Fact]
    public void Provider_recovers_after_a_successful_sample()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x")) { Values = [1] };
        provider.StatusQueue.Enqueue(SampleStatus.Failed);
        provider.StatusQueue.Enqueue(SampleStatus.Failed);
        using var sampler = CreateSampler(time, Options, provider);

        sampler.SampleOnce();
        sampler.SampleOnce();
        Assert.Equal(2, sampler.GetProviderStatuses()[0].ConsecutiveFailures);
        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Active, status.State);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Null(status.LastError);
    }

    [Fact]
    public void Repeated_failures_fault_the_provider_until_the_retry_delay_then_it_is_rediscovered_and_sampled()
    {
        var time = new FakeTimeProvider();
        var broken = new FakeProvider("broken", Info("broken", "x")) { Values = [5], Status = SampleStatus.Failed };
        var healthy = new FakeProvider("healthy", Info("healthy", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, Options, broken, healthy);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        for (var second = 0; second < 3; second++)
        {
            time.SetSeconds(second);
            sampler.SampleOnce();
        }

        var faulted = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, faulted.State);
        Assert.Equal(3, faulted.ConsecutiveFailures);
        Assert.Equal(3, broken.SampleCount);

        // Faulted at t = 2 s with a 10 s delay: not touched until t = 12 s.
        for (var second = 3; second < 12; second++)
        {
            time.SetSeconds(second);
            sampler.SampleOnce();
        }

        Assert.Equal(3, broken.SampleCount);
        Assert.Equal(1, broken.DiscoverCount);
        Assert.True(double.IsNaN(sink.Last.Get("broken/x")));
        Assert.Equal(7, sink.Last.Get("healthy/x"));
        Assert.Equal(12, healthy.SampleCount);

        broken.Status = SampleStatus.Ok;
        time.SetSeconds(12);
        sampler.SampleOnce();
        Assert.Equal(2, broken.DiscoverCount);
        Assert.Equal(3, broken.SampleCount);

        time.SetSeconds(13);
        sampler.SampleOnce();
        Assert.Equal(4, broken.SampleCount);
        Assert.True(broken.LastContext.IsFirstSample);
        Assert.Equal(5, sink.Last.Get("broken/x"));
        var recovered = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Active, recovered.State);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.LastError);
    }

    [Fact]
    public void Permanently_failing_provider_backs_off_exponentially_and_never_rebuilds_the_catalog()
    {
        var time = new FakeTimeProvider();
        var broken = new FakeProvider("broken", Info("broken", "x")) { Status = SampleStatus.Failed };
        var healthy = new FakeProvider("healthy", Info("healthy", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, new SensorSamplerOptions
        {
            MaxConsecutiveFailures = 1,
            FaultRetryDelay = TimeSpan.FromSeconds(10),
            MaxFaultRetryDelay = TimeSpan.FromSeconds(60),
        }, broken, healthy);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;

        var (discoveredAt, sampledAt) = Run(sampler, time, broken, 0, 200);

        // Delays 10, 20, 40, then capped at 60 s; each retry rediscovers, then samples on the next tick.
        Assert.Equal([0, 10, 31, 72, 133, 194], discoveredAt);
        Assert.Equal([0, 11, 32, 73, 134, 195], sampledAt);
        // The retries declare the same layout: no new catalog, no CatalogChanged, no version churn.
        Assert.Single(catalogs);
        Assert.Equal(1, sampler.Catalog.Version);
        Assert.Equal(1, sampler.GetStatistics().CatalogVersion);

        // A successful sample resets the backoff: the next fault waits the base delay again.
        broken.Status = SampleStatus.Ok;
        (discoveredAt, sampledAt) = Run(sampler, time, broken, 201, 256);
        Assert.Equal([255], discoveredAt);
        Assert.Equal([256], sampledAt);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);

        broken.Status = SampleStatus.Failed;
        (discoveredAt, _) = Run(sampler, time, broken, 257, 280);
        Assert.Equal([267], discoveredAt);
        Assert.Equal(1, sampler.Catalog.Version);
    }

    [Fact]
    public void Provider_whose_discovery_always_throws_backs_off_and_never_rebuilds_the_catalog()
    {
        var time = new FakeTimeProvider();
        var broken = new FakeProvider("broken", Info("broken", "x"))
        {
            DiscoverException = new InvalidOperationException("no driver"),
        };
        var healthy = new FakeProvider("healthy", Info("healthy", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, new SensorSamplerOptions
        {
            FaultRetryDelay = TimeSpan.FromSeconds(10),
            MaxFaultRetryDelay = TimeSpan.FromSeconds(60),
        }, broken, healthy);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        var (discoveredAt, sampledAt) = Run(sampler, time, broken, 0, 200);

        Assert.Equal([0, 10, 30, 70, 130, 190], discoveredAt);
        Assert.Empty(sampledAt);
        Assert.Single(catalogs);
        Assert.Equal(1, sampler.Catalog.Version);
        Assert.All(sink.Frames, frame => Assert.Same(catalogs[0], frame.Catalog));
        Assert.Equal(7, sink.Last.Get("healthy/x"));
        Assert.Equal("InvalidOperationException: no driver", sampler.GetProviderStatuses()[0].LastError);
    }

    [Fact]
    public void Provider_faulted_by_an_id_conflict_does_not_rebuild_the_catalog_on_every_retry()
    {
        var time = new FakeTimeProvider();
        var first = new FakeProvider("first", Info("shared", "x")) { Values = [1] };
        var second = new FakeProvider("second", Info("shared", "x")) { Values = [2] };
        using var sampler = CreateSampler(time, new SensorSamplerOptions
        {
            FaultRetryDelay = TimeSpan.FromSeconds(10),
            MaxFaultRetryDelay = TimeSpan.FromSeconds(60),
        }, first, second);
        var catalogs = new List<SensorCatalog>();
        sampler.CatalogChanged += catalogs.Add;

        var (discoveredAt, _) = Run(sampler, time, second, 0, 200);

        Assert.Equal([0, 10, 30, 70, 130, 190], discoveredAt);
        Assert.Equal(ProviderState.Faulted, sampler.GetProviderStatuses()[1].State);
        // Every retry produces the same catalog (the conflicting provider stays excluded), so none is published.
        Assert.Equal([1], catalogs.Select(c => c.Version));
        Assert.Equal(1, sampler.Catalog.Version);
    }

    /// <summary>Ticks once per second from <paramref name="from"/> to <paramref name="to"/> inclusive.</summary>
    private static (List<int> DiscoveredAt, List<int> SampledAt) Run(SensorSampler sampler, FakeTimeProvider time,
        FakeProvider provider, int from, int to)
    {
        var discoveredAt = new List<int>();
        var sampledAt = new List<int>();
        for (var second = from; second <= to; second++)
        {
            var discovers = provider.DiscoverCount;
            var samples = provider.SampleCount;
            time.SetSeconds(second);
            sampler.SampleOnce();
            if (provider.DiscoverCount > discovers)
            {
                discoveredAt.Add(second);
            }

            if (provider.SampleCount > samples)
            {
                sampledAt.Add(second);
            }
        }

        return (discoveredAt, sampledAt);
    }

    [Fact]
    public void Fault_retry_delay_is_converted_with_the_time_provider_frequency()
    {
        var time = new FakeTimeProvider(frequency: 1_000);
        var broken = new FakeProvider("broken", Info("broken", "x")) { Status = SampleStatus.Failed };
        using var sampler = CreateSampler(time, new SensorSamplerOptions
        {
            MaxConsecutiveFailures = 1,
            FaultRetryDelay = TimeSpan.FromSeconds(10),
        }, broken);

        sampler.SampleOnce();
        Assert.Equal(ProviderState.Faulted, sampler.GetProviderStatuses()[0].State);
        time.SetSeconds(9.999);
        sampler.SampleOnce();
        Assert.Equal(1, broken.DiscoverCount);
        time.SetSeconds(10);
        sampler.SampleOnce();
        Assert.Equal(2, broken.DiscoverCount);
    }

    [Fact]
    public void Discover_throwing_faults_the_provider_with_last_error_and_retries_later()
    {
        var time = new FakeTimeProvider();
        var broken = new FakeProvider("broken", Info("broken", "x"))
        {
            DiscoverException = new InvalidOperationException("discover failed"),
        };
        var healthy = new FakeProvider("healthy", Info("healthy", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, Options, broken, healthy);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, status.State);
        Assert.Equal("InvalidOperationException: discover failed", status.LastError);
        Assert.Equal(0, status.SensorCount);
        Assert.Equal(0, broken.SampleCount);
        Assert.False(sink.Last.Has("broken/x"));
        Assert.Equal(7, sink.Last.Get("healthy/x"));

        broken.DiscoverException = null;
        time.SetSeconds(10);
        sampler.SampleOnce();
        time.SetSeconds(11);
        sampler.SampleOnce();

        Assert.Equal(2, broken.DiscoverCount);
        Assert.Equal(1, broken.SampleCount);
        Assert.True(sampler.Catalog.TryGetSensor(Id("broken/x"), out _));
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
    }

    [Fact]
    public void Duplicate_sensor_id_within_one_provider_faults_it()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("dup", Info("dup", "x"), Info("dup", "x"));
        using var sampler = CreateSampler(time, Options, provider);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, status.State);
        Assert.Contains("ArgumentException", status.LastError, StringComparison.Ordinal);
        Assert.Contains("'dup/x' was declared twice", status.LastError, StringComparison.Ordinal);
        Assert.Empty(sampler.Catalog.Sensors);
        Assert.Equal(0, provider.SampleCount);
    }

    [Fact]
    public void Duplicate_sensor_id_across_providers_faults_the_later_provider_naming_the_owner()
    {
        var time = new FakeTimeProvider();
        var first = new FakeProvider("first", Info("shared", "x")) { Values = [1] };
        var second = new FakeProvider("second", Info("second", "own"), Info("shared", "x")) { Values = [2, 3] };
        second.Components.Add(new ComponentInfo(new ComponentId("second"), ComponentKind.Other, "Second"));
        using var sampler = CreateSampler(time, Options, first, second);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        var statuses = sampler.GetProviderStatuses();
        Assert.Equal(ProviderState.Active, statuses[0].State);
        Assert.Equal(ProviderState.Faulted, statuses[1].State);
        Assert.Equal("Sensor id 'shared/x' is already declared by provider 'first'.", statuses[1].LastError);
        Assert.Equal(0, statuses[1].SensorCount);
        Assert.Equal(0, second.SampleCount);
        Assert.Equal(["shared/x"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
        Assert.False(sampler.Catalog.TryGetComponent(new ComponentId("second"), out _));
        Assert.Equal(1, sink.Last.Get("shared/x"));
    }

    [Fact]
    public void Undefined_sensor_kind_is_rejected_and_faults_the_provider()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("bad", Info("bad", "x", kind: (SensorKind)200));
        using var sampler = CreateSampler(time, Options, provider);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, status.State);
        Assert.StartsWith("ArgumentOutOfRangeException", status.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void Registrar_kept_after_discovery_is_sealed()
    {
        var time = new FakeTimeProvider();
        Exception? caught = null;
        var provider = new FakeProvider("keeper", Info("keeper", "x"))
        {
            OnSample = (self, _, in _) =>
            {
                caught = Record.Exception(() => self.LastRegistrar!.AddSensor(Info("keeper", "late")));
                return SampleStatus.Ok;
            },
        };
        using var sampler = CreateSampler(time, Options, provider);

        sampler.SampleOnce();

        Assert.IsType<InvalidOperationException>(caught);
        Assert.Equal(["keeper/x"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
    }

    [Fact]
    public void Registrar_kept_after_discovery_throws_into_the_sample_and_fails_the_provider()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("keeper", Info("keeper", "x"))
        {
            OnSample = static (self, _, in _) =>
            {
                self.LastRegistrar!.AddComponent(new ComponentInfo(new ComponentId("keeper"), ComponentKind.Other,
                    "Keeper"));
                return SampleStatus.Ok;
            },
        };
        using var sampler = CreateSampler(time, Options, provider);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Failing, status.State);
        Assert.StartsWith("InvalidOperationException: Sensors can only be declared", status.LastError,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Minimum_interval_throwing_during_discovery_faults_the_provider()
    {
        var time = new FakeTimeProvider();
        var provider = new ThrowingIntervalProvider();
        using var sampler = CreateSampler(time, Options, provider);

        sampler.SampleOnce();

        var status = sampler.GetProviderStatuses()[0];
        Assert.Equal(ProviderState.Faulted, status.State);
        Assert.Equal("NotSupportedException: no interval", status.LastError);
    }

    private sealed class ThrowingIntervalProvider : ISensorProvider
    {
        public string Name => "interval";

        public TimeSpan MinimumInterval => throw new NotSupportedException("no interval");

        public void Discover(ISensorRegistrar registrar) => registrar.AddSensor(Info("interval", "x"));

        public SampleStatus Sample(SensorWriter writer, in SampleContext context) => SampleStatus.Ok;

        public void Dispose()
        {
        }
    }
}
