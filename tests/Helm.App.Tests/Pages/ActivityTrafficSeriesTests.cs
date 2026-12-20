using Helm.App.ViewModels.Network;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;

namespace Helm.App.Tests.Pages;

/// <summary>Per-app traffic kept for the graphs: what a read returns and how it merges.</summary>
public sealed class ActivityTrafficSeriesTests
{
    private static readonly DateTimeOffset Start = TestData.Start;

    private static TrafficSeries Series(int points, out Core.Sensors.SensorId id)
    {
        var series = new TrafficSeries(ProcessHistoryOptions.DefaultTiers);
        id = TrafficSeries.SensorFor("FIREFOX", TrafficDirection.Receive);
        var data = new HistoryPoint[points];
        for (var i = 0; i < points; i++)
        {
            data[i] = new HistoryPoint(Start + TimeSpan.FromSeconds(10 * i), i, i + 0.5, i + 1);
        }

        series.Set(new() { [id] = data });
        return series;
    }

    [Fact]
    public void The_tiers_follow_the_activity_history_not_the_sensor_history()
    {
        var series = new TrafficSeries(
        [
            new HistoryTier(TimeSpan.FromSeconds(1), 600), new HistoryTier(TimeSpan.FromSeconds(10), 720),
            new HistoryTier(TimeSpan.FromMinutes(2), 720),
        ]);
        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(2)], series.Tiers.Select(static t => t.Resolution));
        Assert.Equal(TimeSpan.FromSeconds(10), series.Finest);
    }

    [Fact]
    public void A_read_returns_the_stored_buckets_that_overlap_the_range()
    {
        var series = Series(100, out var id);
        Span<HistoryPoint> destination = stackalloc HistoryPoint[64];

        // [25 s, 55 s] overlaps the buckets starting at 20, 30, 40 and 50 s.
        var count = series.Read(id, Start + TimeSpan.FromSeconds(25), Start + TimeSpan.FromSeconds(55),
            TimeSpan.FromSeconds(10), destination);

        Assert.Equal(4, count);
        Assert.Equal(Start + TimeSpan.FromSeconds(20), destination[0].Time);
        Assert.Equal(Start + TimeSpan.FromSeconds(50), destination[3].Time);
        Assert.Equal((Start, Start + TimeSpan.FromSeconds(990)), series.GetRange(id));
        Assert.False(series.Contains(TrafficSeries.SensorFor("FIREFOX", TrafficDirection.Send)));
    }

    [Fact]
    public void More_buckets_than_the_destination_holds_are_merged_keeping_min_and_max()
    {
        var series = Series(100, out var id);
        Span<HistoryPoint> destination = stackalloc HistoryPoint[10];

        var count = series.Read(id, Start, Start + TimeSpan.FromSeconds(1000), TimeSpan.FromSeconds(10), destination);

        Assert.Equal(10, count);
        Assert.Equal(0, destination[0].Min);
        Assert.Equal(10, destination[0].Max);
        Assert.Equal(5, destination[0].Average);
        Assert.Equal(100, destination[9].Max);
    }

    [Fact]
    public void Merge_keeps_the_other_series()
    {
        var series = Series(10, out var id);
        var send = TrafficSeries.SensorFor("FIREFOX", TrafficDirection.Send);

        series.Merge(new Dictionary<Core.Sensors.SensorId, HistoryPoint[]>
        {
            [send] = [new HistoryPoint(Start, 1, 1, 1)],
        });

        Assert.True(series.Contains(id));
        Assert.True(series.Contains(send));
    }
}
