using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.History;

public sealed class HistoryStoreBucketTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);

    [Fact]
    public void Samples_in_one_bucket_keep_min_average_and_max()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");

        h.Sample(1);
        h.Time.AdvanceSeconds(0.25);
        h.Sample(5);
        h.Time.AdvanceSeconds(0.5);
        h.Sample(3);

        var points = h.Read("s", HistoryHarness.Start, h.Now, OneSecond);

        var point = Assert.Single(points);
        Assert.Equal(HistoryHarness.Start, point.Time);
        Assert.Equal(1, point.Min);
        Assert.Equal(3, point.Average, 6);
        Assert.Equal(5, point.Max);
        Assert.False(point.IsGap);
    }

    [Fact]
    public void Every_tier_aggregates_its_own_buckets()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");

        // Value = second since start, for 25 s: 1 s buckets hold one value, 10 s buckets ten, 2 min buckets all.
        h.SampleEverySecond(25, static i => i);
        var now = h.Now.AddSeconds(-1);

        var fine = h.Read("s", HistoryHarness.Start, now, OneSecond);
        var medium = h.Read("s", HistoryHarness.Start, now, TenSeconds);
        var coarse = h.Read("s", HistoryHarness.Start, now, TwoMinutes);

        Assert.Equal(25, fine.Length);
        Assert.All(fine, (p, i) =>
        {
            Assert.Equal(HistoryHarness.Start.AddSeconds(i), p.Time);
            Assert.Equal((i, i, i), (p.Min, p.Average, p.Max));
        });
        Assert.Equal(3, medium.Length);
        Assert.Equal((0, 4.5, 9), (medium[0].Min, medium[0].Average, medium[0].Max));
        Assert.Equal((10, 14.5, 19), (medium[1].Min, medium[1].Average, medium[1].Max));
        Assert.Equal((20, 22, 24), (medium[2].Min, medium[2].Average, medium[2].Max));
        Assert.Equal(HistoryHarness.Start.AddSeconds(20), medium[2].Time);
        var all = Assert.Single(coarse);
        Assert.Equal((0, 12, 24), (all.Min, all.Average, all.Max));
    }

    [Fact]
    public void Bucket_numbers_are_floor_of_time_over_resolution()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");

        // 9.999 s still belongs to the first 10 s bucket; 10.0 s starts the next.
        h.Time.SetSeconds(9.999);
        h.Sample(1);
        h.Time.SetSeconds(10);
        h.Sample(2);

        var medium = h.Read("s", HistoryHarness.Start, h.Now, TenSeconds);

        Assert.Equal(2, medium.Length);
        Assert.Equal((HistoryHarness.Start, 1.0), (medium[0].Time, medium[0].Average));
        Assert.Equal((HistoryHarness.Start.AddSeconds(10), 2.0), (medium[1].Time, medium[1].Average));
    }

    [Fact]
    public void Nan_and_infinite_values_are_not_counted()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s", "never");

        h.Sample(2, double.NaN);
        h.Sample(double.NaN, double.NaN);
        h.Sample(double.PositiveInfinity, double.NaN);
        h.Sample(4, double.NegativeInfinity);
        h.Time.AdvanceSeconds(1);
        h.Sample(double.NaN, double.NaN);

        var points = h.Read("s", HistoryHarness.Start, h.Now, OneSecond);

        Assert.Equal(2, points.Length);
        Assert.Equal((2, 3, 4), (points[0].Min, points[0].Average, points[0].Max));
        Assert.True(points[1].IsGap);
        Assert.True(double.IsNaN(points[1].Min) && double.IsNaN(points[1].Max));
        Assert.False(h.Store.Contains(new SensorId("never")));
        Assert.Empty(h.Read("never", HistoryHarness.Start, h.Now, OneSecond));
    }

    [Fact]
    public void Missing_seconds_read_as_gaps()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");

        h.Sample(1);
        h.Time.AdvanceSeconds(5);
        h.Sample(2);

        var points = h.Read("s", HistoryHarness.Start, h.Now, OneSecond);

        Assert.Equal(6, points.Length);
        Assert.Equal(1, points[0].Average);
        Assert.All(points[1..5], static p => Assert.True(p.IsGap));
        Assert.Equal(2, points[5].Average);
    }

    [Fact]
    public void Stale_ring_slots_from_before_a_long_pause_read_as_gaps()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");
        h.SampleEverySecond(10, static i => 100 + i);

        // HELM "not running" for two full turns of the 1 s ring: the slots still hold the old buckets.
        h.Time.SetSeconds(1205);
        h.Sample(7);

        var recent = h.Read("s", h.Now.AddSeconds(-20), h.Now, OneSecond);

        Assert.Equal(21, recent.Length);
        Assert.All(recent[..^1], static p => Assert.True(p.IsGap));
        Assert.Equal(7, recent[^1].Average);
    }

    [Fact]
    public void Ring_wrap_overwrites_the_oldest_bucket()
    {
        var tiers = new[] { new HistoryTier(OneSecond, 4), new HistoryTier(TenSeconds, 3) };
        using var h = new HistoryHarness(tiers: tiers);
        h.SetSensors("s");

        h.SampleEverySecond(6, static i => i);
        var now = h.Now.AddSeconds(-1);

        // At 6 s the 4-slot 1 s tier still holds seconds 2..5, but its window (3..6 s) is shorter than one 10 s bucket:
        // the boundary rounds up to the coarser resolution, so the 10 s tier answers and nothing is drawn twice.
        var points = h.Read("s", HistoryHarness.Start.AddSeconds(2), now, OneSecond);

        var point = Assert.Single(points);
        Assert.Equal((HistoryHarness.Start, 0.0, 2.5, 5.0), (point.Time, point.Min, point.Average, point.Max));
    }

    [Fact]
    public void Read_mixes_tiers_coarse_for_older_and_fine_for_recent_data()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");
        h.SampleEverySecond(1000, static i => i);
        h.Time.AdvanceSeconds(-1);

        var points = h.Read("s", HistoryHarness.Start, h.Now, OneSecond);

        // 1 s tier covers the last 600 s (400..999); 10 s buckets 0..390 come from tier 1.
        Assert.Equal(40 + 600, points.Length);
        for (var i = 0; i < 40; i++)
        {
            Assert.Equal(HistoryHarness.Start.AddSeconds(i * 10), points[i].Time);
            Assert.Equal((i * 10, (i * 10) + 4.5, (i * 10) + 9), (points[i].Min, points[i].Average, points[i].Max));
        }

        for (var i = 0; i < 600; i++)
        {
            var point = points[40 + i];
            Assert.Equal(HistoryHarness.Start.AddSeconds(400 + i), point.Time);
            Assert.Equal(400 + i, point.Average);
        }
    }

    [Fact]
    public void Read_starts_at_the_coarsest_tier_not_finer_than_the_requested_resolution()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");
        h.SampleEverySecond(1000, static i => i);
        h.Time.AdvanceSeconds(-1);

        var tenSeconds = h.Read("s", HistoryHarness.Start, h.Now, TimeSpan.FromSeconds(30));
        var hourly = h.Read("s", HistoryHarness.Start, h.Now, TimeSpan.FromHours(1));
        var subSecond = h.Read("s", h.Now.AddSeconds(-2), h.Now, TimeSpan.FromMilliseconds(100));

        Assert.Equal(100, tenSeconds.Length);
        Assert.All(tenSeconds, static (p, i) => Assert.Equal(HistoryHarness.Start.AddSeconds(i * 10), p.Time));
        Assert.Equal(9, hourly.Length);
        Assert.Equal((960, 979.5, 999), (hourly[^1].Min, hourly[^1].Average, hourly[^1].Max));
        Assert.Equal([997.0, 998, 999], subSecond.Select(static p => p.Average));
    }

    [Fact]
    public void Read_returns_buckets_that_overlap_the_range_and_nothing_in_the_future()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");
        h.SampleEverySecond(30, static i => i);
        h.Time.AdvanceSeconds(-1);

        // 10.5 .. 19.5 overlaps the 10 s bucket at 10 only; 25 .. now+1 h stops at the current bucket.
        var inside = h.Read("s", HistoryHarness.Start.AddSeconds(10.5), HistoryHarness.Start.AddSeconds(19.5),
            TenSeconds);
        var future = h.Read("s", HistoryHarness.Start.AddSeconds(25), h.Now.AddHours(1), OneSecond);

        Assert.Equal(HistoryHarness.Start.AddSeconds(10), Assert.Single(inside).Time);
        Assert.Equal(5, future.Length);
        Assert.Equal(29, future[^1].Average);
    }

    [Fact]
    public void Read_stops_when_the_destination_is_full_and_rejects_empty_ranges()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");
        h.SampleEverySecond(30, static i => i);

        var three = h.Read("s", HistoryHarness.Start, h.Now, OneSecond, capacity: 3);
        var reversed = h.Read("s", h.Now, HistoryHarness.Start, OneSecond);

        Assert.Equal([0.0, 1, 2], three.Select(static p => p.Average));
        Assert.Empty(reversed);
        Assert.Equal(0, h.Store.Read(new SensorId("s"), HistoryHarness.Start, h.Now, OneSecond, []));
    }

    [Fact]
    public void Get_range_reports_the_oldest_and_newest_bucket_with_data()
    {
        using var h = new HistoryHarness();
        h.SetSensors("s");

        Assert.Null(h.Store.GetRange(new SensorId("s")));

        h.Time.SetSeconds(130);
        h.SampleEverySecond(6, static i => i);

        var range = h.Store.GetRange(new SensorId("s"));

        // Oldest is the 2 min bucket that holds the first sample, newest the 1 s bucket of the last one.
        Assert.NotNull(range);
        Assert.Equal((HistoryHarness.Start.AddSeconds(120), HistoryHarness.Start.AddSeconds(135)), range.Value);
        Assert.Null(h.Store.GetRange(new SensorId("missing")));
    }

    [Fact]
    public void Works_as_a_sampler_sink()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", TestSensors.Info("p", "x")) { Values = [3] };
        using var sampler = TestSensors.CreateSampler(time, provider);
        using var store = new HistoryStore(new HistoryStoreOptions { TimeProvider = time });
        sampler.AddSink(store);

        sampler.SampleOnce();
        provider.Values = [5];
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        var buffer = new HistoryPoint[8];
        var count = store.Read(new SensorId("p/x"), FakeTimeProvider.Epoch, time.GetUtcNow(), OneSecond, buffer);

        Assert.Equal([3.0, 5], buffer[..count].Select(static p => p.Average));
    }

    [Theory]
    [InlineData(500, 10)]
    [InlineData(1000, 0)]
    public void Options_are_validated(int resolutionMs, int capacity)
    {
        var tiers = new[] { new HistoryTier(TimeSpan.FromMilliseconds(resolutionMs), capacity) };

        Assert.ThrowsAny<ArgumentException>(() => new HistoryStore(new HistoryStoreOptions { Tiers = tiers }));
    }

    [Fact]
    public void Options_reject_unordered_tiers_and_a_cap_below_one_sensor()
    {
        var unordered = new[] { new HistoryTier(TenSeconds, 10), new HistoryTier(OneSecond, 10) };

        Assert.Throws<ArgumentException>(() => new HistoryStore(new HistoryStoreOptions { Tiers = unordered }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryStore(new HistoryStoreOptions
        {
            MaxFileBytes = 8192,
        }));
    }

    [Fact]
    public void Default_layout_is_about_40_kib_per_sensor()
    {
        using var store = new HistoryStore(new HistoryStoreOptions());

        // 2,040 buckets × 20 B + a 256 B directory entry = 41,056 B per sensor; 32 MiB holds 817 sensors.
        Assert.Equal(817, store.SensorCapacity);
        Assert.Equal(0, store.FileBytes);
        Assert.Equal(3, store.Tiers.Count);
    }

    [Fact]
    public void Disposed_store_ignores_samples_and_reads_nothing()
    {
        var h = new HistoryHarness();
        h.SetSensors("s");
        h.Sample(1);

        h.Dispose();
        h.Dispose();
        h.Sample(2);

        Assert.Empty(h.Read("s", HistoryHarness.Start, h.Now, OneSecond));
        Assert.False(h.Store.Contains(new SensorId("s")));
        Assert.Null(h.Store.GetRange(new SensorId("s")));
        h.Store.Flush();
    }
}
