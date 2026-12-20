using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Helm.App.Graphs;

namespace Helm.App.Tests.Pages;

/// <summary>The Performance page's device tiles: the last minute fills the tile's free space and stays inside it.</summary>
public sealed class PerformanceDeviceTileTests
{
    [AvaloniaFact]
    public void Device_tiles_give_the_sparkline_the_free_space_and_clip_it()
    {
        using var window = new PerformanceWindow("performance");
        window.Advance(30);

        var list = window.Find<ListBox>("DeviceList");
        var sparklines = list.GetVisualDescendants().OfType<Sparkline>().ToList();
        Assert.NotEmpty(sparklines);
        foreach (var spark in sparklines)
        {
            var tile = spark.FindAncestorOfType<ListBoxItem>()!;
            // Larger than the old fixed 64 × 36 and inside its tile.
            Assert.True(spark.Bounds.Width > 72, $"sparkline is {spark.Bounds.Width} px wide");
            Assert.True(spark.Bounds.Height >= 36, $"sparkline is {spark.Bounds.Height} px high");
            var right = spark.TranslatePoint(new Point(spark.Bounds.Width, spark.Bounds.Height), tile)!.Value;
            Assert.True(right.X <= tile.Bounds.Width && right.Y <= tile.Bounds.Height, $"sparkline ends at {right}");
            Assert.True(spark.ClipToBounds);
        }

        Assert.True(sparklines.First().PointCount > 20);
        Screenshots.Save(window.Window, "Performance_device_list");
    }
}
