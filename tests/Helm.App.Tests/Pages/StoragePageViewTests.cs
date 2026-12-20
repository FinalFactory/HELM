using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Helm.App.Graphs;

namespace Helm.App.Tests.Pages;

public sealed class StoragePageViewTests
{
    [AvaloniaFact]
    public void Storage_page_renders_disks_totals_and_pressure()
    {
        using var window = new PageWindow(new PageFakeSession(), "storage");
        window.Session.Tick(2);
        PageWindow.Pump();

        var read = window.Find<TimeGraph>("ReadGraph");
        Assert.True(read.Bounds.Width > 300, $"Read graph is {read.Bounds.Width} px wide");
        Assert.True(read.Columns.Count > 300);
        Assert.Same(read.CursorModel, window.Find<TimeGraph>("WriteGraph").CursorModel);
        Assert.Equal(2, window.Find<ListBox>("DiskList").ItemCount);
        var extras = window.Find<Border>("ExtrasPanel");
        Assert.True(extras.IsVisible);
        Assert.True(window.Fits(extras));
        Assert.Equal(2, window.Find<ItemsControl>("ExtraTiles").ItemCount);
        Assert.True(window.Fits(window.Find<ListBox>("DiskList")));
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Storage_page_on_a_platform_without_disk_temperatures_or_psi()
    {
        using var window = new PageWindow(new PageFakeSession(new PageFakeOptions
        {
            DiskTemperature = false,
            Pressure = false,
        }), "storage");

        Assert.False(window.Find<Border>("ExtrasPanel").IsVisible);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Storage_page_with_demo_data()
    {
        var time = new Helm.App.DesignData.ManualTimeProvider(TestData.Start);
        var session = TestData.Session(time);
        using var window = new PageWindow(session, "storage");
        time.Advance(TimeSpan.FromSeconds(1));
        session.Tick();
        PageWindow.Pump();

        var page = window.Page<Helm.App.ViewModels.Pages.StoragePageViewModel>();
        Assert.NotEmpty(page.Disks);
        Assert.True(window.Fits(window.Find<ListBox>("DiskList")));
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Storage_page_without_disks_explains()
    {
        using var window = new PageWindow(new PageFakeSession(new PageFakeOptions { Disks = false, Pressure = false }),
            "storage");

        var empty = window.Find<TextBlock>("EmptyText");
        Assert.True(empty.IsVisible);
        Assert.Contains("no individual disks", empty.Text, StringComparison.Ordinal);
        Screenshots.Save(window.Window);
    }
}
