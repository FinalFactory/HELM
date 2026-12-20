using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Helm.App.DesignData;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.Core.Sensors;

namespace Helm.App.Tests;

/// <summary>
/// The shared graph controls build brushes, labels and geometry only when their inputs change: a redraw for a pointer
/// move or a sample with the same scale reuses them. Value labels wider than the mockup's column widen it.
/// </summary>
public sealed class GraphRenderingTests
{
    [AvaloniaFact]
    public void Cursor_before_the_first_sample_does_not_crash_rendering()
    {
        var cursor = new GraphCursor();
        cursor.MoveTo(0.25);
        var graph = new TimeGraph { CursorModel = cursor };
        var window = new Window { Width = 800, Height = 300, Content = graph };
        try
        {
            window.Show();
            Pump();
            Assert.Equal(0, graph.Vertices.Count);
            graph.Now = TestData.Start;
            Pump();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Value_labels_wider_than_the_column_widen_it_and_percentages_keep_the_mockup_width()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        var memory = session.Latest.Catalog.FindFirst(SensorRole.MemoryUsed)!;
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var bytes = new TimeGraph
        {
            Height = 200, History = session.History, Sensor = memory.Id, Now = session.Latest.Time,
            Maximum = SyntheticSignals.MemoryTotalBytes,
            ValueFormat = v => ValueFormatter.Default.Format(v, SensorUnit.Byte).ToString(),
        };
        var percent = new TimeGraph
        {
            Height = 200, History = session.History, Sensor = cpu.Id, Now = session.Latest.Time, Maximum = 100,
            AxisFormat = v => ValueFormatter.Default.FormatAxis(v, SensorUnit.Percent),
        };
        var window = new Window { Width = 800, Height = 500, Content = new StackPanel { Children = { bytes, percent } } };
        window.Show();
        Pump();

        // "64.0 GiB" at 11 px mono needs more than the 30 px the mockup reserves for "100".
        Assert.True(bytes.ValueColumnWidth > 38, $"value column is {bytes.ValueColumnWidth} px");
        Assert.True(bytes.PlotRect.Width + bytes.ValueColumnWidth <= bytes.Bounds.Width + 0.5);
        // The level of detail follows the plot width: never more vertices than pixels.
        Assert.InRange(bytes.Vertices.Count, bytes.PlotRect.Width / 3, bytes.PlotRect.Width);
        Assert.Equal(38, percent.ValueColumnWidth);
        window.Close();
    }

    [AvaloniaFact]
    public void A_burst_of_incidents_is_drawn_as_one_mark_and_separate_ones_stay_separate()
    {
        // Regression: a frequently hanging editor produced 100 incidents within an hour, a solid wall of markers.
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var now = session.Latest.Time;
        var burst = Enumerable.Range(0, 40).Select(i => new GraphMarker(now.AddMinutes(-30).AddSeconds(-i), Guid.NewGuid()));
        var separate = new[] { new GraphMarker(now.AddSeconds(-5), Guid.NewGuid()), new GraphMarker(now.AddHours(-6), Guid.NewGuid()) };
        var graph = new TimeGraph
        {
            Height = 200, History = session.History, Sensor = cpu.Id, Now = now, Maximum = 100,
            Markers = [.. separate, .. burst],
        };
        var window = new Window { Width = 800, Height = 300, Content = graph };
        window.Show();
        Pump();

        Assert.Equal(3, graph.DrawnMarkerCount);
        window.Close();
    }

    [AvaloniaFact]
    public void Pointer_moves_and_samples_with_the_same_scale_reuse_labels_and_data()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var cursor = new GraphCursor();
        var graph = new TimeGraph
        {
            Height = 200, History = session.History, Sensor = cpu.Id, Now = session.Latest.Time, Maximum = 100,
            CursorModel = cursor,
        };
        var window = new Window { Width = 800, Height = 300, Content = graph };
        window.Show();
        Pump();
        var labels = graph.LabelBuildCount;
        var reloads = graph.ReloadCount;
        Assert.True(labels >= 1);

        for (var i = 0; i < 5; i++)
        {
            cursor.MoveTo(0.2 + i * 0.1);
            Pump();
        }

        Assert.Equal(labels, graph.LabelBuildCount);
        Assert.Equal(reloads, graph.ReloadCount);

        // A new sample reloads the data once; with a fixed scale and width the labels stay.
        time.Advance(TimeSpan.FromSeconds(1));
        session.Tick();
        graph.Now = session.Latest.Time;
        Pump();
        Assert.Equal(reloads + 1, graph.ReloadCount);
        Assert.Equal(labels, graph.LabelBuildCount);

        // Switching the axis changes the ticks: labels are rebuilt.
        graph.Axis = graph.Axis.WithMode(TimeAxisMode.Linear);
        Pump();
        Assert.Equal(labels + 1, graph.LabelBuildCount);
        window.Close();
    }

    [AvaloniaFact]
    public void A_sparkline_builds_its_line_once_per_data_change()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var spark = new Sparkline
        {
            Width = 72, Height = 44, History = session.History, Sensor = cpu.Id, Now = session.Latest.Time,
        };
        var window = new Window { Width = 200, Height = 100, Content = spark };
        window.Show();
        Pump();
        var builds = spark.GeometryBuildCount;
        Assert.Equal(1, builds);

        spark.InvalidateVisual();
        Pump();
        Assert.Equal(builds, spark.GeometryBuildCount);

        time.Advance(TimeSpan.FromSeconds(1));
        spark.Now = time.GetUtcNow();
        Pump();
        Assert.Equal(builds + 1, spark.GeometryBuildCount);
        window.Close();
    }

    [AvaloniaFact]
    public void The_heat_strip_draws_unavailable_cores_as_empty_cells()
    {
        var strip = new CoreHeatStrip
        {
            Values = [0, 50, double.NaN, 100], VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        var window = new Window { Width = 200, Height = 60, Content = strip };
        window.Show();
        Pump();

        Assert.Equal(CoreHeatStrip.CellHeight, strip.Bounds.Height);
        Assert.Equal(0, CoreHeatStrip.GetOpacity(double.NaN));
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        window.Close();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
