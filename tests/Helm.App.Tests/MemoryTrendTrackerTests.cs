using Helm.App.Formatting;
using Helm.App.ViewModels;
using Helm.Core.Processes;

namespace Helm.App.Tests;

/// <summary>
/// The memory trend over several process samples (<see cref="MemoryTrendTracker"/>): slow leaks read growing, allocator
/// noise reads steady, a new process reads "new", and an application's trend follows its total when processes start
/// or exit.
/// </summary>
public sealed class MemoryTrendTrackerTests
{
    private const double KiB = 1024;
    private const double MiB = 1024 * 1024;
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    private static ProcessInfo Process(int pid, double privateBytes, string group = "app", long start = 0,
        ProcessFields unavailable = ProcessFields.None) =>
        new(pid, 1, start == 0 ? 1_000 + pid : start, group, "/usr/bin/" + group, "flo", group, 1,
            (ulong)(privateBytes * 1.2), (ulong)privateBytes, 1, 1, 0, 0, Unavailable: unavailable);

    private static ProcessSnapshot Snapshot(int second, params ProcessInfo[] processes) =>
        new(Start + TimeSpan.FromSeconds(second), ProcessFields.PrivateBytes | ProcessFields.StartTime, processes);

    /// <summary>Feeds <paramref name="samples"/> snapshots 2 s apart with the bytes of each process at that sample.</summary>
    private static MemoryTrendTracker Feed(int samples, Func<int, ProcessInfo[]> processesAt)
    {
        var tracker = new MemoryTrendTracker();
        for (var i = 0; i < samples; i++)
        {
            tracker.Observe(Snapshot(i * 2, processesAt(i)));
        }

        return tracker;
    }

    [Fact]
    public void A_slow_steady_leak_reads_growing()
    {
        // 100 KiB/s (350 MiB/h): 200 KiB per 2 s sample, under the old single-sample threshold of 256 KiB, so the
        // old trend showed it steady on every sample.
        var tracker = Feed(5, i => [Process(1, 500 * MiB + i * 200 * KiB)]);
        var trend = tracker.Process(Process(1, 0));

        Assert.Equal(ProcessTrend.Up, trend.Trend);
        Assert.Equal(100 * KiB, trend.BytesPerSecond, 6);
        Assert.Equal(5, trend.Samples);
        Assert.Equal(TimeSpan.FromSeconds(8), trend.Span);
        Assert.Equal("Growing: private memory +5.9 MiB/min over the last 8.0 s (5 samples).",
            ProcessColumns.TrendToolTip(trend, ValueFormatter.Default));
    }

    [Fact]
    public void Allocator_noise_of_a_busy_process_reads_steady()
    {
        // ±3 MiB from sample to sample around 1 GiB: big single deltas (the old trend flipped up and down), no slope.
        double[] wobble = [0, 3, -3, 3, -3];
        var tracker = Feed(5, i => [Process(1, 1024 * MiB + wobble[i] * MiB)]);

        var trend = tracker.Process(Process(1, 0));
        Assert.Equal(ProcessTrend.Flat, trend.Trend);
        Assert.Contains("reads steady", ProcessColumns.TrendToolTip(trend, ValueFormatter.Default), StringComparison.Ordinal);
    }

    [Fact]
    public void A_large_process_needs_a_proportional_slope()
    {
        // 32 KiB/s is above the absolute floor (16 KiB/s) but below 0.25 % per minute of 8 GiB (about 350 KiB/s).
        var tracker = Feed(5, i => [Process(1, 8192 * MiB + i * 64 * KiB)]);

        Assert.Equal(ProcessTrend.Flat, tracker.Process(Process(1, 0)).Trend);
        Assert.Equal(8192 * MiB * MemoryTrendTracker.RelativePerMinute / 60, MemoryTrendTracker.Threshold(8192 * MiB));
    }

    [Fact]
    public void Shrinking_reads_down()
    {
        var tracker = Feed(4, i => [Process(1, 700 * MiB - i * 20 * MiB)]);

        var trend = tracker.Process(Process(1, 0));
        Assert.Equal(ProcessTrend.Down, trend.Trend);
        Assert.Equal("−600.0 MiB/min", ProcessColumns.TrendRate(trend.BytesPerSecond, ValueFormatter.Default, withSign: true));
    }

    [Fact]
    public void A_process_with_fewer_than_three_samples_is_new_without_a_rate()
    {
        var tracker = Feed(2, i => [Process(1, 100 * MiB + i * 50 * MiB)]);

        var trend = tracker.Process(Process(1, 0));
        Assert.Equal(ProcessTrend.New, trend.Trend);
        Assert.True(double.IsNaN(trend.BytesPerSecond));
        Assert.False(trend.IsKnown);
        Assert.Equal("New: a trend needs 3 samples of private memory (2 so far).",
            ProcessColumns.TrendToolTip(trend, ValueFormatter.Default));
    }

    [Fact]
    public void A_reused_pid_is_another_process()
    {
        // Same pid, other start time: the new process starts its own series.
        var tracker = Feed(4, i => [Process(7, 100 * MiB + i * 10 * MiB, start: 5)]);
        tracker.Observe(Snapshot(8, Process(7, 900 * MiB, start: 99)));

        Assert.Equal(ProcessTrend.New, tracker.Process(Process(7, 0, start: 99)).Trend);
        Assert.Equal(ProcessTrend.Unknown, tracker.Process(Process(7, 0, start: 5)).Trend);
    }

    [Fact]
    public void An_application_that_opens_a_process_reads_growing()
    {
        // brave ×3, steady; at the fourth sample a renderer with 150 MiB appears (and another trims 1 MiB).
        var tracker = Feed(5, i =>
        {
            List<ProcessInfo> list =
            [
                Process(1, 400 * MiB, "brave"), Process(2, 300 * MiB - (i >= 2 ? 1 * MiB : 0), "brave"),
                Process(3, 200 * MiB, "brave"),
            ];
            if (i >= 3)
            {
                list.Add(Process(4, 150 * MiB, "brave"));
            }

            return [.. list];
        });

        Assert.Equal(ProcessTrend.Up, tracker.Group("brave").Trend);
        Assert.Equal(ProcessTrend.New, tracker.Process(Process(4, 0)).Trend);
    }

    [Fact]
    public void An_application_whose_process_exits_reads_shrinking()
    {
        // A renderer with 300 MiB exits after the second sample.
        var tracker = Feed(5, i => i < 2
            ? [Process(1, 400 * MiB, "brave"), Process(2, 300 * MiB, "brave")]
            : [Process(1, 400 * MiB, "brave")]);

        Assert.Equal(ProcessTrend.Down, tracker.Group("brave").Trend);
        Assert.Equal(ProcessTrend.Unknown, tracker.Process(Process(2, 0)).Trend); // gone: forgotten
    }

    [Fact]
    public void Unreadable_values_and_snapshots_without_private_memory_are_unknown()
    {
        var tracker = Feed(5, i => [Process(1, 100 * MiB, unavailable: ProcessFields.PrivateBytes)]);
        Assert.Equal(ProcessTrend.Unknown, tracker.Process(Process(1, 0)).Trend);

        tracker = Feed(5, i => [Process(2, 100 * MiB + i * MiB)]);
        tracker.Observe(new ProcessSnapshot(Start + TimeSpan.FromMinutes(1), ProcessFields.StartTime, [Process(2, 1)]));
        Assert.Equal(ProcessTrend.Unknown, tracker.Process(Process(2, 0)).Trend);
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void A_snapshot_seen_twice_is_one_sample()
    {
        var tracker = new MemoryTrendTracker();
        var snapshot = Snapshot(0, Process(1, 100 * MiB));
        tracker.Observe(snapshot);
        tracker.Observe(snapshot);
        tracker.Observe(Snapshot(2, Process(1, 100 * MiB)));

        Assert.Equal(2, tracker.Process(Process(1, 0)).Samples);

        // The clock moved back an hour: the series start over instead of waiting for the clock to catch up.
        tracker.Observe(Snapshot(-3600, Process(1, 100 * MiB)));
        Assert.Equal(1, tracker.Process(Process(1, 0)).Samples);
        tracker.Observe(Snapshot(-3598, Process(1, 100 * MiB)));
        Assert.Equal(2, tracker.Process(Process(1, 0)).Samples);
    }

    [Fact]
    public void Memory_is_bounded_by_the_processes_alive_and_steady_state_allocates_nothing()
    {
        var tracker = new MemoryTrendTracker();
        var time = 0;

        // 2000 short-lived processes over time, 300 alive at any moment: entries of exited ones are dropped.
        for (var wave = 0; wave < 20; wave++)
        {
            var processes = Enumerable.Range(wave * 100, 300).Select(pid => Process(pid, 10 * MiB, "g" + pid % 40)).ToArray();
            tracker.Observe(Snapshot(time += 2, processes));
        }

        Assert.Equal(300 + 40, tracker.Count);

        var steady = Enumerable.Range(0, 300).Select(pid => Process(pid, 10 * MiB + pid, "g" + pid % 40)).ToArray();
        var snapshots = Enumerable.Range(0, 10).Select(i => Snapshot(time + 2 + i * 2, steady)).ToArray();
        tracker.Observe(snapshots[0]);
        tracker.Observe(snapshots[1]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 2; i < snapshots.Length; i++)
        {
            tracker.Observe(snapshots[i]);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(300 + 40, tracker.Count);
    }
}
