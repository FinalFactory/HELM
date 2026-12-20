using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.Core.Tests.History;

public sealed class HistoryStoreCatalogTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    /// <summary>Two small tiers: 656 bytes per sensor.</summary>
    internal static readonly HistoryTier[] SmallTiers =
        [new(TimeSpan.FromSeconds(1), 10), new(TimeSpan.FromSeconds(10), 10)];

    internal static long BytesFor(int sensors) => 4096 + (sensors * 656L);

    [Fact]
    public void Sensors_keep_their_history_across_catalog_changes()
    {
        using var h = new HistoryHarness();
        h.SetSensors("a", "b");
        h.Sample(1, 10);
        h.Time.AdvanceSeconds(1);

        // "a" disappears, "c" appears, and "b" moves to another index.
        h.SetSensors("c", "b");
        h.Sample(300, 20);
        h.Time.AdvanceSeconds(1);

        // "a" returns at yet another index.
        h.SetSensors("b", "c", "a");
        h.Sample(30, 301, 2);

        Assert.Equal([1.0, double.NaN, 2], Averages(h, "a"));
        Assert.Equal([10.0, 20, 30], Averages(h, "b"));
        Assert.Equal([double.NaN, 300, 301], Averages(h, "c"));
        Assert.True(h.Store.Contains(new SensorId("a")));
    }

    [Fact]
    public void A_sensor_absent_from_the_catalog_is_still_readable()
    {
        using var h = new HistoryHarness();
        h.SetSensors("gone");
        h.Sample(5);
        h.Time.AdvanceSeconds(1);
        h.SetSensors("other");
        h.Sample(1);

        Assert.True(h.Store.Contains(new SensorId("gone")));
        Assert.Equal([5.0, double.NaN], Averages(h, "gone"));
    }

    [Fact]
    public void Full_store_evicts_the_absent_sensor_updated_longest_ago()
    {
        using var h = new HistoryHarness(tiers: SmallTiers, maxFileBytes: BytesFor(2));
        Assert.Equal(2, h.Store.SensorCapacity);
        h.SetSensors("a", "b");
        h.Sample(1, 2);
        h.Time.AdvanceSeconds(1);
        h.Sample(double.NaN, 3);
        h.Time.AdvanceSeconds(1);

        h.SetSensors("c");
        h.Sample(9);

        Assert.False(h.Store.Contains(new SensorId("a")));
        Assert.Empty(h.Read("a", HistoryHarness.Start, h.Now, OneSecond));
        Assert.True(h.Store.Contains(new SensorId("b")));
        Assert.Equal([2.0, 3], Averages(h, "b")[..2]);

        // The evicted column was cleared: "c" does not inherit "a"'s buckets.
        Assert.Equal([double.NaN, double.NaN, 9], Averages(h, "c"));
        Assert.Null(h.Store.Diagnostic);
    }

    [Fact]
    public void Full_store_never_evicts_sensors_of_the_current_catalog()
    {
        using var h = new HistoryHarness(tiers: SmallTiers, maxFileBytes: BytesFor(2));
        h.SetSensors("a", "b", "c");

        h.Sample(1, 2, 3);
        h.Time.AdvanceSeconds(1);
        h.Sample(1, 2, 3);

        Assert.True(h.Store.Contains(new SensorId("a")));
        Assert.True(h.Store.Contains(new SensorId("b")));
        Assert.False(h.Store.Contains(new SensorId("c")));
        Assert.Contains("'c'", h.Store.Diagnostic, StringComparison.Ordinal);

        // After a topology change that drops "a", "c" gets a's column.
        h.Time.AdvanceSeconds(1);
        h.SetSensors("b", "c");
        h.Sample(2, 3);

        Assert.False(h.Store.Contains(new SensorId("a")));
        Assert.True(h.Store.Contains(new SensorId("c")));
    }

    [Fact]
    public void Ids_too_long_for_the_directory_are_not_recorded()
    {
        using var h = new HistoryHarness();
        var longId = "x/" + new string('k', 300);
        h.SetSensors(longId, "short");

        h.Sample(1, 2);

        Assert.False(h.Store.Contains(new SensorId(longId)));
        Assert.True(h.Store.Contains(new SensorId("short")));
        Assert.Contains("longer than", h.Store.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_catalog_with_the_same_sensors_keeps_writing_the_same_columns()
    {
        using var h = new HistoryHarness();
        h.SetSensors("a", "b");
        h.Sample(1, 2);
        h.SetSensors("a", "b");
        h.Sample(3, 4);

        var a = Assert.Single(h.Read("a", HistoryHarness.Start, h.Now, OneSecond));
        Assert.Equal((1, 2, 3), (a.Min, a.Average, a.Max));
    }

    private static double[] Averages(HistoryHarness h, string id) =>
        [.. h.Read(id, HistoryHarness.Start, h.Now, OneSecond).Select(static p => p.Average)];
}
