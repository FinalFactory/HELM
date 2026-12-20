using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Core.Sensors.Standard;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests;

public sealed class MemorySensorProviderTests
{
    private const ulong GiB = 1UL << 30;

    private const MemoryFields AllFields = MemoryFields.Total | MemoryFields.Available | MemoryFields.Used |
        MemoryFields.Cached | MemoryFields.SwapTotal | MemoryFields.SwapUsed | MemoryFields.CommitTotal |
        MemoryFields.CommitLimit;

    [Fact]
    public void Used_is_derived_as_total_minus_available()
    {
        var source = new FakeMemorySource(MemoryFields.Total | MemoryFields.Available)
        {
            Reading = new MemoryReading { Total = 16 * GiB, Available = 4 * GiB, Used = 1 },
        };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        Assert.Equal(SampleStatus.Ok, harness.Prime());

        Assert.Equal(["memory/total", "memory/used", "memory/utilization", "memory/available"], harness.Ids);
        Assert.Equal(16.0 * GiB, harness["memory/total"]);
        Assert.Equal(12.0 * GiB, harness["memory/used"]);
        Assert.Equal(4.0 * GiB, harness["memory/available"]);
        Assert.Equal(75, harness["memory/utilization"]);
    }

    [Fact]
    public void Platform_used_is_preferred_over_the_derived_value()
    {
        var source = new FakeMemorySource(MemoryFields.Total | MemoryFields.Available | MemoryFields.Used)
        {
            Reading = new MemoryReading { Total = 16 * GiB, Available = 4 * GiB, Used = 10 * GiB },
        };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        harness.Prime();

        Assert.Equal(10.0 * GiB, harness["memory/used"]);
        Assert.Equal(62.5, harness["memory/utilization"]);
    }

    [Fact]
    public void Used_without_total_has_no_utilization()
    {
        var source = new FakeMemorySource(MemoryFields.Used)
        {
            Reading = new MemoryReading { Used = 3 * GiB },
        };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        harness.Prime();

        Assert.Equal(["memory/used"], harness.Ids);
        Assert.Equal(3.0 * GiB, harness["memory/used"]);
    }

    [Theory]
    [InlineData(MemoryFields.None)]
    [InlineData(MemoryFields.Total)]
    [InlineData(MemoryFields.Available)]
    public void Used_is_not_declared_when_it_cannot_be_derived(MemoryFields fields)
    {
        var harness = new ProviderHarness(new MemorySensorProvider(new FakeMemorySource(fields)));

        Assert.False(harness.Has("memory/used"));
        Assert.False(harness.Has("memory/utilization"));
    }

    [Fact]
    public void No_supported_fields_declares_only_the_component()
    {
        var harness = new ProviderHarness(new MemorySensorProvider(new FakeMemorySource(MemoryFields.None)));

        Assert.Empty(harness.Ids);
        var component = Assert.Single(harness.Components);
        Assert.Equal(ComponentIds.Memory, component.Id);
        Assert.Equal(ComponentKind.Memory, component.Kind);
        Assert.Equal(ComponentIds.System, component.Parent);
    }

    [Fact]
    public void Every_supported_field_has_its_sensor_id_and_role()
    {
        var source = new FakeMemorySource(AllFields)
        {
            Reading = new MemoryReading
            {
                Total = 32 * GiB, Available = 8 * GiB, Used = 20 * GiB, Cached = 6 * GiB,
                SwapTotal = 4 * GiB, SwapUsed = 1 * GiB, CommitTotal = 30 * GiB, CommitLimit = 40 * GiB,
            },
        };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        harness.Prime();

        Assert.Equal(6.0 * GiB, harness["memory/cached"]);
        Assert.Equal(4.0 * GiB, harness["memory/swap/total"]);
        Assert.Equal(1.0 * GiB, harness["memory/swap/used"]);
        Assert.Equal(30.0 * GiB, harness["memory/commit/total"]);
        Assert.Equal(40.0 * GiB, harness["memory/commit/limit"]);
        Assert.Equal(SensorRole.MemoryTotal, harness.Info("memory/total").Role);
        Assert.Equal(SensorRole.MemoryUsed, harness.Info("memory/used").Role);
        Assert.Equal(SensorRole.MemoryAvailable, harness.Info("memory/available").Role);
        Assert.Equal(SensorRole.MemoryUtilization, harness.Info("memory/utilization").Role);
        Assert.Equal(SensorRole.SwapTotal, harness.Info("memory/swap/total").Role);
        Assert.Equal(SensorRole.SwapUsed, harness.Info("memory/swap/used").Role);
        Assert.Equal(SensorRole.CommitTotal, harness.Info("memory/commit/total").Role);
        Assert.Equal(SensorRole.CommitLimit, harness.Info("memory/commit/limit").Role);
        Assert.Equal(SensorRole.None, harness.Info("memory/cached").Role);
        Assert.Equal(SensorKind.Utilization, harness.Info("memory/utilization").Kind);
        Assert.All(harness.Ids.Where(id => id != "memory/utilization"),
            id => Assert.Equal(SensorKind.Data, harness.Info(id).Kind));
    }

    [Fact]
    public void Unsupported_fields_are_not_declared()
    {
        var harness = new ProviderHarness(new MemorySensorProvider(
            new FakeMemorySource(MemoryFields.Total | MemoryFields.Available | MemoryFields.SwapTotal)));

        Assert.True(harness.Has("memory/swap/total"));
        Assert.False(harness.Has("memory/swap/used"));
        Assert.False(harness.Has("memory/cached"));
        Assert.False(harness.Has("memory/commit/total"));
        Assert.False(harness.Has("memory/commit/limit"));
    }

    [Fact]
    public void Available_above_total_makes_derived_used_unavailable()
    {
        var source = new FakeMemorySource(MemoryFields.Total | MemoryFields.Available)
        {
            Reading = new MemoryReading { Total = 4 * GiB, Available = 5 * GiB },
        };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        harness.Prime();

        Assert.True(double.IsNaN(harness["memory/used"]));
        Assert.True(double.IsNaN(harness["memory/utilization"]));
        Assert.Equal(4.0 * GiB, harness["memory/total"]);
    }

    [Fact]
    public void Zero_total_leaves_utilization_unavailable()
    {
        var source = new FakeMemorySource(MemoryFields.Total | MemoryFields.Used)
        {
            Reading = new MemoryReading { Total = 0, Used = GiB },
        };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        harness.Prime();

        Assert.True(double.IsNaN(harness["memory/utilization"]));
    }

    [Fact]
    public void Read_failure_reports_failed()
    {
        var source = new FakeMemorySource(MemoryFields.Total) { Fail = true };
        var harness = new ProviderHarness(new MemorySensorProvider(source));

        Assert.Equal(SampleStatus.Failed, harness.Prime());
    }

    [Fact]
    public void Rediscovery_follows_changed_supported_fields()
    {
        var source = new FakeMemorySource(MemoryFields.Total | MemoryFields.Available);
        var harness = new ProviderHarness(new MemorySensorProvider(source));
        source.SupportedFields = MemoryFields.Total;

        harness.Discover();

        Assert.Equal(["memory/total"], harness.Ids);
    }

    [Fact]
    public void Used_bytes_helper()
    {
        var reading = new MemoryReading { Total = 100, Available = 30, Used = 50 };

        Assert.Equal(50, MemorySensorProvider.UsedBytes(MemoryFields.Used, reading));
        Assert.Equal(70, MemorySensorProvider.UsedBytes(MemoryFields.Total | MemoryFields.Available, reading));
        Assert.True(double.IsNaN(MemorySensorProvider.UsedBytes(MemoryFields.None,
            new MemoryReading { Total = 1, Available = 2 })));
    }
}
