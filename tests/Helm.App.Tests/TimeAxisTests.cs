using Helm.App.Graphs;

namespace Helm.App.Tests;

public sealed class TimeAxisTests
{
    private static readonly TimeAxis Log = TimeAxis.Default;
    private static readonly TimeAxis Linear = TimeAxis.Default.WithMode(TimeAxisMode.Linear);

    [Fact]
    public void Log_maps_now_to_the_right_edge_and_the_span_to_the_left_edge()
    {
        Assert.Equal(1, Log.ToX(0), 12);
        Assert.Equal(0, Log.ToX(TimeSpan.FromHours(24)), 12);
    }

    [Fact]
    public void Log_follows_the_spec_formula()
    {
        // x = 1 − ln(1 + t/t0) / ln(1 + T/t0), t0 = 30 s, T = 24 h
        var expected = 1 - Math.Log(1 + 300.0 / 30) / Math.Log(1 + 86400.0 / 30);
        Assert.Equal(expected, Log.ToX(300), 12);
    }

    [Theory]
    [InlineData(6 * 3600, 17.4)]
    [InlineData(3600, 39.8)]
    [InlineData(600, 61.8)]
    [InlineData(60, 86.2)]
    public void Log_ticks_sit_where_the_mockup_draws_them(double ageSeconds, double percent)
    {
        Assert.Equal(percent, Math.Round(Log.ToX(ageSeconds) * 100, 1));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.17)]
    [InlineData(0.5)]
    [InlineData(0.9)]
    [InlineData(1.0)]
    public void ToAge_inverts_ToX_in_both_modes(double x)
    {
        Assert.Equal(x, Log.ToX(Log.ToAgeSeconds(x)), 9);
        Assert.Equal(x, Linear.ToX(Linear.ToAgeSeconds(x)), 9);
    }

    [Fact]
    public void Ages_outside_the_span_are_clamped()
    {
        Assert.Equal(0, Log.ToX(TimeSpan.FromDays(3)));
        Assert.Equal(1, Log.ToX(-5));
        Assert.Equal(86400, Log.ToAgeSeconds(-1), 6);
        Assert.Equal(0, Log.ToAgeSeconds(2), 6);
    }

    [Fact]
    public void Linear_is_proportional()
    {
        Assert.Equal(0.75, Linear.ToX(TimeSpan.FromHours(6)), 12);
        Assert.Equal(0.5, Linear.ToX(TimeSpan.FromHours(12)), 12);
    }

    [Fact]
    public void Log_ticks_on_a_wide_graph_are_the_spec_ages_left_to_right()
    {
        var ticks = Log.GetTicks(800);

        Assert.Equal(["24 h", "6 h", "1 h", "10 min", "1 min", "now"], ticks.Select(t => t.Label));
        Assert.Equal([0, 17.4, 39.8, 61.8, 86.2, 100], ticks.Select(t => Math.Round(t.X * 100, 1)));
        Assert.Equal(TickAnchor.Start, ticks[0].Anchor);
        Assert.Equal(TickAnchor.End, ticks[^1].Anchor);
        Assert.True(ticks[^1].IsNow);
    }

    [Fact]
    public void Ten_seconds_appears_only_when_the_graph_is_wide_enough()
    {
        Assert.DoesNotContain(Log.GetTicks(800), t => t.Label == "10 s");

        var wide = Log.GetTicks(1800);
        var tenSeconds = Assert.Single(wide, t => t.Label == "10 s");
        Assert.Equal(1 - Math.Log(1 + 10.0 / 30) / Math.Log(1 + 86400.0 / 30), tenSeconds.X, 12);
    }

    [Fact]
    public void Narrow_graphs_drop_ticks_by_priority_without_overlap()
    {
        var ticks = Log.GetTicks(240);

        Assert.Contains(ticks, t => t.Label == "24 h");
        Assert.Contains(ticks, t => t.Label == "now");
        Assert.Contains(ticks, t => t.Label == "1 h");
        Assert.True(ticks.Count < 6);
        for (var i = 1; i < ticks.Count; i++)
        {
            Assert.True(ticks[i].X > ticks[i - 1].X);
        }
    }

    [Fact]
    public void Linear_ticks_split_a_day_into_quarters()
    {
        var ticks = Linear.GetTicks(800);

        Assert.Equal(["24 h", "18 h", "12 h", "6 h", "now"], ticks.Select(t => t.Label));
        Assert.Equal([0, 25, 50, 75, 100], ticks.Select(t => Math.Round(t.X * 100, 1)));
    }

    [Fact]
    public void Linear_ticks_for_two_hours_step_by_thirty_minutes()
    {
        var axis = new TimeAxis(TimeSpan.FromHours(2), TimeSpan.FromSeconds(30), TimeAxisMode.Linear);

        Assert.Equal(["2 h", "90 min", "1 h", "30 min", "now"], axis.GetTicks(800).Select(t => t.Label));
    }

    [Fact]
    public void Decade_bands_alternate_in_log_mode_and_vanish_in_linear_mode()
    {
        var bands = Log.GetDecadeBands();

        // 10–100 s and 1000–10 000 s; the next band would start at 100 000 s, beyond the 24 h span.
        Assert.Equal(2, bands.Count);
        Assert.Equal(Log.ToX(100), bands[0].Left, 12);
        Assert.Equal(Log.ToX(10), bands[0].Right, 12);
        Assert.Equal(Log.ToX(10000), bands[1].Left, 12);
        Assert.Equal(Log.ToX(1000), bands[1].Right, 12);

        var week = new TimeAxis(TimeSpan.FromDays(7), TimeSpan.FromSeconds(30), TimeAxisMode.Logarithmic);
        Assert.Equal(0, week.GetDecadeBands()[^1].Left, 12); // the last band is clamped to the span
        Assert.Empty(Linear.GetDecadeBands());
    }

    [Fact]
    public void Invalid_span_or_knee_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TimeAxis(TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeAxisMode.Logarithmic));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TimeAxis(TimeSpan.FromHours(1), TimeSpan.Zero, TimeAxisMode.Logarithmic));
    }
}
