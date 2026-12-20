using Avalonia.Media;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests;

/// <summary>The shared helpers every page uses: moments, ages, spans, the time axis from the settings, metric colours, markers.</summary>
public sealed class FormattingAdditionsTests
{
    /// <summary>A fixed zone two hours east of UTC, so the expectations do not depend on the machine.</summary>
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test+2", TimeSpan.FromHours(2), "Test+2",
        "Test+2");

    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero); // 14:00 local

    [Fact]
    public void FormatMoment_shows_the_clock_today_and_the_date_otherwise()
    {
        Assert.Equal("13:48:01", ValueFormatter.FormatMoment(Now.AddMinutes(-11).AddSeconds(-59), Now, Zone));
        // 21:30 UTC on Oct 9 is 23:30 local on Oct 9: another day.
        Assert.Equal("Oct 9 23:30:00", ValueFormatter.FormatMoment(new DateTimeOffset(2026, 10, 9, 21, 30, 0,
            TimeSpan.Zero), Now, Zone));
        // 22:30 UTC on Oct 9 is already Oct 10 local: today.
        Assert.Equal("00:30:00", ValueFormatter.FormatMoment(new DateTimeOffset(2026, 10, 9, 22, 30, 0,
            TimeSpan.Zero), Now, Zone));
        Assert.Equal("Dec 31 2025 23:00:00", ValueFormatter.FormatMoment(new DateTimeOffset(2025, 12, 31, 21, 0, 0,
            TimeSpan.Zero), Now, Zone));
    }

    [Fact]
    public void FormatDateTime_is_sortable_to_the_minute()
    {
        Assert.Equal("2026-10-07 07:48",
            ValueFormatter.FormatDateTime(new DateTimeOffset(2026, 10, 7, 5, 48, 59, TimeSpan.Zero), Zone));
    }

    [Theory]
    [InlineData(0.4, "now")]
    [InlineData(-30, "now")]
    [InlineData(40, "40 s ago")]
    [InlineData(12 * 60 + 10, "12 min ago")]
    [InlineData(3 * 3600 + 50 * 60, "4 h ago")]
    [InlineData(30 * 3600, "30 h ago")]
    [InlineData(3 * 86400 + 3600, "3 d ago")]
    public void FormatAgo_rounds_to_the_largest_whole_unit(double seconds, string expected)
    {
        Assert.Equal(expected, ValueFormatter.FormatAgo(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(0.84, "0.8 s")]
    [InlineData(1.43, "1.4 s")]
    [InlineData(12, "12.0 s")]
    [InlineData(125, "2 min 5 s")]
    [InlineData(180, "3 min 0 s")]
    [InlineData(4800, "1 h 20 min")]
    [InlineData(-1, "—")]
    public void FormatSpan_reads_like_a_duration(double seconds, string expected)
    {
        Assert.Equal(expected, ValueFormatter.FormatSpan(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void TimeAxis_FromSettings_takes_knee_span_and_mode_and_defaults_invalid_values()
    {
        var display = new DisplaySettings { TimeAxisKneeSeconds = 10, TimeAxisSpanHours = 2 };
        var axis = TimeAxis.FromSettings(display, logarithmic: false);
        Assert.Equal(TimeSpan.FromHours(2), axis.Span);
        Assert.Equal(TimeSpan.FromSeconds(10), axis.Knee);
        Assert.Equal(TimeAxisMode.Linear, axis.Mode);

        var broken = TimeAxis.FromSettings(new DisplaySettings
        {
            TimeAxisKneeSeconds = 0, TimeAxisSpanHours = double.NaN,
        }, logarithmic: true);
        Assert.Equal(TimeAxis.Default.Span, broken.Span);
        Assert.Equal(TimeAxis.Default.Knee, broken.Knee);
        Assert.Equal(TimeAxisMode.Logarithmic, broken.Mode);
    }

    [Fact]
    public void MetricPalette_ForComponent_gives_every_kind_its_metric_colour_and_others_neutral()
    {
        var palette = new MetricPalette(new DisplaySettings { MetricColors = { ["gpu"] = "#112233" } });

        Assert.Equal(palette.Cpu, palette.ForComponent(ComponentKind.CpuPackage));
        Assert.Equal(palette.Memory, palette.ForComponent(ComponentKind.Memory));
        Assert.Equal(Color.Parse("#112233"), palette.ForComponent(ComponentKind.Gpu));
        Assert.Equal(palette.Network, palette.ForComponent(ComponentKind.NetworkInterface));
        Assert.Equal(palette.Disk, palette.ForComponent(ComponentKind.Storage));
        Assert.Equal(MetricPalette.Neutral, palette.ForComponent(ComponentKind.Battery));
        Assert.Equal(MetricPalette.Neutral, palette.ForComponent(null));
    }

    [Fact]
    public void Markers_are_placed_on_the_axis_and_hit_only_at_their_head()
    {
        var axis = TimeAxis.Default.WithMode(TimeAxisMode.Linear); // 24 h over the width
        var marker = new GraphMarker(Now - TimeSpan.FromHours(6), Guid.NewGuid());
        var tooOld = new GraphMarker(Now - TimeSpan.FromHours(25), Guid.NewGuid());
        var future = new GraphMarker(Now + TimeSpan.FromMinutes(1), Guid.NewGuid());
        Assert.Equal(0.75, GraphMarkers.XOf(marker, axis, Now)!.Value, 6);
        Assert.Null(GraphMarkers.XOf(tooOld, axis, Now));
        Assert.Null(GraphMarkers.XOf(future, axis, Now));
        Assert.Null(GraphMarkers.XOf(marker, axis, default));

        IReadOnlyList<GraphMarker> markers = [tooOld, marker, future];
        Assert.Equal(marker, GraphMarkers.HitTest(markers, axis, Now, 800, 600 + 4, 3));
        Assert.Null(GraphMarkers.HitTest(markers, axis, Now, 800, 600 + 9, 3)); // beside the head
        Assert.Null(GraphMarkers.HitTest(markers, axis, Now, 800, 600, GraphMarkers.HeadHeight + 1)); // below it
        Assert.Null(GraphMarkers.HitTest([], axis, Now, 800, 600, 3));
    }
}
