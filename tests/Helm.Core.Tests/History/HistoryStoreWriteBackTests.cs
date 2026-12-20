using Helm.Core.History;

namespace Helm.Core.Tests.History;

/// <summary>
/// Disk writes of the history file: a bucket is written into the file once it is complete, and the background
/// collector does not write tiers finer than its sampling interval.
/// </summary>
public sealed class HistoryStoreWriteBackTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TwoMinutes = TimeSpan.FromMinutes(2);

    [Fact]
    public void Each_bucket_is_written_into_the_file_once_when_it_is_complete()
    {
        using var h = new HistoryHarness();
        h.SetSensors("a");

        // One 2-minute bucket of 1 s samples: 120 tier-0 buckets, 12 tier-1 buckets, 1 tier-2 bucket.
        h.SampleEverySecond(120, static i => i);

        // Completed: 119 of tier 0, 11 of tier 1; the newest of each tier is still being filled.
        Assert.Equal(119 + 11, h.Store.BucketWrites);
        h.Sample(1000);
        Assert.Equal(120 + 12 + 1, h.Store.BucketWrites);
    }

    [Fact]
    public void Reads_see_the_buckets_still_being_filled()
    {
        using var h = new HistoryHarness();
        h.SetSensors("a");
        h.SampleEverySecond(30, static _ => 10);

        var coarse = h.Read("a", HistoryHarness.Start, h.Now, TwoMinutes);
        var fine = h.Read("a", h.Now - OneSecond, h.Now - OneSecond, OneSecond);

        Assert.Equal(10, coarse[^1].Average);
        Assert.Equal(10, Assert.Single(fine).Average);
        Assert.Equal(29 + 2, h.Store.BucketWrites);
    }

    [Fact]
    public void Flush_and_dispose_write_the_buckets_still_being_filled()
    {
        using var file = new TempHistoryFile();
        var time = new Fakes.FakeTimeProvider();
        using (var h = new HistoryHarness(file.Path, time: time))
        {
            h.SetSensors("a");
            h.SampleEverySecond(30, static _ => 7);
            var before = h.Store.BucketWrites;
            h.Store.Flush();
            Assert.Equal(before + 3, h.Store.BucketWrites);
        }

        using var reopened = new HistoryHarness(file.Path, time: time);
        var coarse = reopened.Read("a", HistoryHarness.Start, reopened.Now, TwoMinutes);
        Assert.Equal(7, coarse[^1].Average);
    }

    [Fact]
    public void A_background_store_does_not_write_tiers_finer_than_the_sampling_interval()
    {
        using var h = new HistoryHarness();
        h.SetSensors("a");
        h.Store.MinimumResolution = TenSeconds;
        var values = new double[1];
        for (var i = 0; i < 6; i++)
        {
            values[0] = i;
            h.Sample(values);
            h.Time.AdvanceSeconds(10);
        }

        var fine = h.Read("a", HistoryHarness.Start, h.Now, OneSecond);
        var tenSeconds = h.Read("a", HistoryHarness.Start, h.Now, TenSeconds);

        Assert.All(fine, static p => Assert.True(p.IsGap));
        Assert.Equal([0.0, 1, 2, 3, 4, 5], tenSeconds[..6].Select(static p => p.Average));

        // Back in the foreground: every tier again.
        h.Store.MinimumResolution = TimeSpan.Zero;
        h.Sample(42);
        Assert.Equal(42, h.Read("a", h.Now, h.Now, OneSecond)[0].Average);
    }
}
