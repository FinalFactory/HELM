using Helm.Core.History;

namespace Helm.Core.Tests.History;

/// <summary>
/// The shared tier rules. The store and the collector client both read through them, so the IPC equivalence test
/// cannot catch a mistake here; these checks pin the rules against an independent brute-force definition.
/// </summary>
public sealed class HistorySegmentsTests
{
    private static readonly HistoryTier[] Tiers =
    [
        new(TimeSpan.FromSeconds(1), 60),
        new(TimeSpan.FromSeconds(10), 30),
        new(TimeSpan.FromSeconds(60), 20),
    ];

    [Theory]
    [InlineData(7, 2, 3, 4)]
    [InlineData(-7, 2, -4, -3)]
    [InlineData(-8, 2, -4, -4)]
    [InlineData(0, 5, 0, 0)]
    [InlineData(-1, 5, -1, 0)]
    public void Floor_and_ceiling_division_round_towards_their_infinities(long value, long divisor, long floor, long ceiling)
    {
        Assert.Equal(floor, HistorySegments.FloorDiv(value, divisor));
        Assert.Equal(ceiling, HistorySegments.CeilDiv(value, divisor));
    }

    [Theory]
    [InlineData(0.5, 0)]
    [InlineData(1, 0)]
    [InlineData(9.9, 0)]
    [InlineData(10, 1)]
    [InlineData(59, 1)]
    [InlineData(3600, 2)]
    public void First_tier_is_the_coarsest_not_coarser_than_the_resolution(double seconds, int expected)
    {
        var resolution = TimeSpan.FromSeconds(seconds);
        Assert.Equal(expected, HistorySegments.FirstTier(Tiers, resolution));
        Assert.Equal(expected, HistorySegments.FirstTier([.. Tiers.Select(static t => t.Resolution.Ticks)], resolution));
    }

    [Fact]
    public void Times_round_trip_through_epoch_ticks()
    {
        var time = new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.FromHours(2));
        var ticks = HistorySegments.ToEpochTicks(time);
        Assert.Equal(time.UtcTicks - new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, ticks);
        Assert.Equal(time, HistorySegments.ToTime(ticks));
    }

    [Fact]
    public void Segments_at_a_known_moment()
    {
        // 12:34:56.5 on day 100: tier 0 holds 12:33:57–12:34:56, tier 1 12:30:00–12:34:59 (30 × 10 s, rounded),
        // tier 2 12:15–12:34.
        var second = TimeSpan.TicksPerSecond;
        var now = (100L * 86_400 * second) + (((12 * 3600) + (34 * 60) + 56) * second) + (second / 2);
        Span<long> low = stackalloc long[3];
        Span<long> high = stackalloc long[3];
        HistorySegments.Compute(Tiers, 0, now, low, high);

        var day = 100L * 86_400 * second;
        long At(int h, int m, int s) => day + (((h * 3600) + (m * 60) + s) * second);
        Assert.Equal(At(12, 34, 57), high[0]);
        // Tier 0's window starts 12:33:57; rounded up to tier 1's 10 s it is 12:34:00.
        Assert.Equal(At(12, 34, 0), low[0]);
        Assert.Equal(At(12, 34, 0), high[1]);
        // Tier 1's window starts 12:30:00 (bucket 12:34:50 minus 29 × 10 s); already a whole minute.
        Assert.Equal(At(12, 30, 0), low[1]);
        Assert.Equal(At(12, 30, 0), high[2]);
        Assert.Equal(At(12, 15, 0), low[2]);
    }

    [Fact]
    public void Segments_cover_the_retained_time_exactly_once_with_buckets_still_in_their_ring()
    {
        var random = new Random(4711);
        Span<long> low = stackalloc long[3];
        Span<long> high = stackalloc long[3];
        for (var round = 0; round < 300; round++)
        {
            var now = (long)(random.NextDouble() * 400 * 86_400) * TimeSpan.TicksPerSecond + random.Next(10_000_000);
            var first = random.Next(3);
            HistorySegments.Compute(Tiers, first, now, low, high);

            var firstResolution = Tiers[first].Resolution.Ticks;
            Assert.Equal((HistorySegments.FloorDiv(now, firstResolution) + 1) * firstResolution, high[first]);
            for (var t = first; t < Tiers.Length; t++)
            {
                Assert.True(low[t] <= high[t], $"tier {t}: low after high");
                if (t > first)
                {
                    // Contiguous: a coarser tier ends where the finer one starts.
                    Assert.Equal(low[t - 1], high[t]);
                }

                if (t + 1 < Tiers.Length)
                {
                    Assert.Equal(0, low[t] % Tiers[t + 1].Resolution.Ticks);
                }

                // Every bucket a read takes from this segment is still in the tier's ring at "now".
                var resolution = Tiers[t].Resolution.Ticks;
                var current = HistorySegments.FloorDiv(now, resolution);
                var (firstNumber, lastNumber) = HistorySegments.BucketRange(resolution, low[t], high[t], 0, long.MaxValue / 2);
                if (firstNumber <= lastNumber)
                {
                    Assert.True(firstNumber > current - Tiers[t].Capacity, $"tier {t}: bucket {firstNumber} already overwritten");
                    Assert.True(lastNumber <= current, $"tier {t}: bucket {lastNumber} in the future");
                }
            }
        }
    }

    [Fact]
    public void Bucket_range_clips_to_the_read_and_the_segment()
    {
        var s = TimeSpan.TicksPerSecond;
        // Segment [100 s, 200 s) at 10 s, read [125 s, 150 s]: buckets 12 (120 s) to 15 (150 s).
        Assert.Equal((12L, 15L), HistorySegments.BucketRange(10 * s, 100 * s, 200 * s, 125 * s, 150 * s));
        // Read beyond the segment: buckets 10 to 19.
        Assert.Equal((10L, 19L), HistorySegments.BucketRange(10 * s, 100 * s, 200 * s, 0, 1000 * s));
        // Before the epoch: nothing below bucket 0.
        Assert.Equal(0L, HistorySegments.BucketRange(10 * s, -100 * s, 50 * s, -100 * s, 40 * s).First);
    }
}
