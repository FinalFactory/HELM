using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.History;

/// <summary><see cref="HistoryStore.Record"/>: samples keyed by the caller instead of a sensor catalog.</summary>
public sealed class HistoryStoreRecordTests
{
    private static readonly SensorId A = new("proc/a/cpu");
    private static readonly SensorId B = new("proc/b/cpu");
    private static readonly SensorId C = new("proc/c/cpu");

    [Fact]
    public void Keyed_samples_are_aggregated_like_sensor_samples()
    {
        using var history = new HistoryHarness();
        for (var i = 0; i < 4; i++)
        {
            history.Store.Record(history.Now, [A, B], [10 + i, 100]);
            history.Time.AdvanceSeconds(1);
        }

        var points = history.Read(A.Value, HistoryHarness.Start, HistoryHarness.Start, TimeSpan.FromSeconds(10));
        var point = Assert.Single(points);
        Assert.Equal(10, point.Min);
        Assert.Equal(11.5, point.Average, 3);
        Assert.Equal(13, point.Max);
        Assert.True(history.Store.Contains(B));
        Assert.False(history.Store.Contains(C));
    }

    [Fact]
    public void Ids_without_a_finite_value_get_no_column()
    {
        using var history = new HistoryHarness();
        history.Store.Record(history.Now, [A, B], [double.NaN, double.PositiveInfinity]);

        Assert.False(history.Store.Contains(A));
        Assert.False(history.Store.Contains(B));
    }

    [Fact]
    public void Mismatched_lengths_are_rejected()
    {
        using var history = new HistoryHarness();
        Assert.Throws<ArgumentException>(() => history.Store.Record(history.Now, [A, B], [1]));
    }

    [Fact]
    public void A_full_store_evicts_the_key_updated_longest_ago()
    {
        // Room for exactly two columns at the default tiers.
        var perSensor = HistoryLayout.BytesPerSensor(HistoryStoreOptions.DefaultTiers);
        using var history = new HistoryHarness(maxFileBytes: HistoryLayout.HeaderBytes + 2 * perSensor);
        Assert.Equal(2, history.Store.SensorCapacity);

        history.Store.Record(history.Now, [A], [1]);
        history.Time.AdvanceSeconds(1);
        history.Store.Record(history.Now, [B], [2]);
        history.Time.AdvanceSeconds(1);
        history.Store.Record(history.Now, [C], [3]);

        Assert.False(history.Store.Contains(A));
        Assert.True(history.Store.Contains(B));
        Assert.True(history.Store.Contains(C));
        Assert.Null(history.Store.Diagnostic);
    }

    [Fact]
    public void Columns_written_by_the_same_call_are_never_evicted()
    {
        var perSensor = HistoryLayout.BytesPerSensor(HistoryStoreOptions.DefaultTiers);
        using var history = new HistoryHarness(maxFileBytes: HistoryLayout.HeaderBytes + 2 * perSensor);

        history.Store.Record(history.Now, [A, B, C], [1, 2, 3]);

        Assert.True(history.Store.Contains(A));
        Assert.True(history.Store.Contains(B));
        Assert.False(history.Store.Contains(C));
        Assert.Contains("History is full", history.Store.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void Keyed_columns_survive_a_restart()
    {
        using var file = new TempHistoryFile();
        var time = new FakeTimeProvider();
        using (var history = new HistoryHarness(file.Path, time: time))
        {
            history.Store.Record(history.Now, [A], [42]);
        }

        using var reopened = new HistoryHarness(file.Path, time: time);
        var point = Assert.Single(reopened.Read(A.Value, HistoryHarness.Start, HistoryHarness.Start,
            TimeSpan.FromSeconds(1)));
        Assert.Equal(42, point.Average);
    }

    [Fact]
    public void Recording_known_keys_allocates_nothing()
    {
        using var history = new HistoryHarness();
        SensorId[] ids = [A, B];
        double[] values = [1, 2];
        history.Store.Record(history.Now, ids, values);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            history.Time.AdvanceSeconds(1);
            history.Store.Record(history.Now, ids, values);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Catalog_sensors_evict_keyed_columns_but_not_the_other_way_round()
    {
        var perSensor = HistoryLayout.BytesPerSensor(HistoryStoreOptions.DefaultTiers);
        using var history = new HistoryHarness(maxFileBytes: HistoryLayout.HeaderBytes + 2 * perSensor);
        history.SetSensors("cpu/utilization");
        history.Sample(5);
        history.Time.AdvanceSeconds(1);
        history.Store.Record(history.Now, [A], [1]);
        history.Time.AdvanceSeconds(1);
        history.Store.Record(history.Now, [B], [2]);

        // The catalog sensor is live, so the keyed column A (older than B) made room.
        Assert.True(history.Store.Contains(new SensorId("cpu/utilization")));
        Assert.False(history.Store.Contains(A));
        Assert.True(history.Store.Contains(B));
    }
}
