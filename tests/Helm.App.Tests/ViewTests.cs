using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.Views;
using Helm.Core.Sensors;

namespace Helm.App.Tests;

/// <summary>
/// The real window on the headless Skia renderer, driven by mouse and keyboard input. Every test saves a frame to
/// artifacts/ui-screenshots for visual review.
/// </summary>
public sealed class ViewTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(IReadOnlySet<SensorRole>? missing = null, int width = 1440, int height = 900)
        {
            Time = new ManualTimeProvider(TestData.Start);
            Session = TestData.Session(Time, missing);
            ViewModel = new MainViewModel(Session);
            Window = new MainWindow(ViewModel) { Width = width, Height = height };
            Window.Show();
            Pump();
        }

        public ManualTimeProvider Time { get; }
        public FakeSession Session { get; }
        public MainViewModel ViewModel { get; }
        public MainWindow Window { get; }

        /// <summary>The graph of the Overview card for a vital ("memory", "network", "gpu", "disk").</summary>
        public TimeGraph CardGraph(string key) => Card(key).GetVisualDescendants().OfType<TimeGraph>().Single();

        public VitalTile Card(string key) =>
            Window.GetVisualDescendants().OfType<VitalTile>().Single(t => ((VitalViewModel)t.DataContext!).Key == key);

        public T Find<T>(string name)
            where T : Control =>
            Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ??
            throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");

        public void Click(Control control)
        {
            var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
            Window.MouseMove(center);
            Window.MouseDown(center, MouseButton.Left);
            Window.MouseUp(center, MouseButton.Left);
            Pump();
        }

        public void Advance(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                Session.Tick();
            }

            Pump();
        }

        public static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Window.Close();
            ViewModel.Dispose();
            Session.Dispose();
        }
    }

    [AvaloniaFact]
    public void Overview_renders_at_1440x900()
    {
        using var fixture = new Fixture();
        fixture.Advance(3);

        var graph = fixture.Find<TimeGraph>("CpuGraph");
        Assert.True(graph.Bounds.Width > 600, $"CPU graph is {graph.Bounds.Width} px wide");
        Assert.True(graph.Bounds.Height > 200, $"CPU graph is {graph.Bounds.Height} px high");
        Assert.True(graph.Vertices.Count > 300, $"{graph.Vertices.Count} vertices");
        Assert.Equal(4, fixture.Find<ItemsControl>("Cards").ItemCount);
        Assert.Equal("workstation", fixture.Find<TextBlock>("HostNameText").Text);
        Assert.Equal("412 processes", fixture.Find<TextBlock>("ProcessCountText").Text);

        // Every panel fits inside the window: nothing overflows the right or bottom edge.
        var processPanel = fixture.Find<ProcessTable>("ProcessPanel");
        var panelRight = processPanel.TranslatePoint(new Point(processPanel.Bounds.Width, processPanel.Bounds.Height),
            fixture.Window)!.Value;
        Assert.True(panelRight.X <= 1440 && panelRight.Y <= 900, $"Process panel ends at {panelRight}");

        Screenshots.Save(fixture.Window);
    }

    [AvaloniaFact]
    public void Embedded_fonts_are_applied()
    {
        using var fixture = new Fixture();

        var value = fixture.Find<TextBlock>("CpuValueText");
        Assert.Equal("JetBrains Mono", value.FontFamily.Name);
        Assert.Equal("Barlow", fixture.Window.FontFamily.Name);

        // The glyph typeface really resolved to the embedded font, not a fallback.
        var typeface = new Avalonia.Media.Typeface(value.FontFamily);
        Assert.True(Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(typeface, out var glyphs));
        Assert.Equal("JetBrains Mono", glyphs.FamilyName);
        var sans = new Avalonia.Media.Typeface(fixture.Window.FontFamily);
        Assert.True(Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(sans, out var sansGlyphs));
        Assert.Equal("Barlow", sansGlyphs.FamilyName);
    }

    [AvaloniaFact]
    public void Rail_navigates_between_pages()
    {
        using var fixture = new Fixture();
        var buttons = fixture.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("nav")).ToList();
        Assert.Equal(14, buttons.Count); // 13 views + Settings
        Assert.Contains(buttons, b => (string?)b.Tag == "activity"); // Analyze → Network activity

        fixture.Click(buttons.Single(b => (string?)b.Tag == "processes"));

        Assert.IsType<Helm.App.ViewModels.Pages.ProcessesPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.Empty(fixture.Window.GetVisualDescendants().OfType<OverviewView>());
        Screenshots.Save(fixture.Window);

        fixture.Click(fixture.Find<Button>("SettingsNavButton"));
        Assert.Equal("settings", fixture.ViewModel.CurrentPage?.Key);

        fixture.Click(buttons.Single(b => (string?)b.Tag == "overview"));
        Assert.Single(fixture.Window.GetVisualDescendants().OfType<OverviewView>());
    }

    /// <summary>
    /// At the smallest window the rail must still show every entry (the last one, Network activity, used to slide
    /// under Settings): every nav button lies inside the rail, above Settings, no two overlap, and nothing scrolls.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(960, 600)]
    [InlineData(1440, 900)]
    public void Rail_shows_every_entry_at_the_window_size(int width, int height)
    {
        using var fixture = new Fixture(width: width, height: height);
        var rail = fixture.Find<Border>("Rail");
        var settings = fixture.Find<Button>("SettingsNavButton");
        var railRect = WindowRect(rail, fixture.Window);
        var settingsRect = WindowRect(settings, fixture.Window);
        var buttons = fixture.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("nav") && !ReferenceEquals(b, settings)).ToList();

        Assert.Equal(13, buttons.Count);
        Assert.True(settingsRect.Bottom <= railRect.Bottom + 0.5, $"Settings ends at {settingsRect.Bottom}");
        var rects = buttons.Select(b => WindowRect(b, fixture.Window)).ToList();
        for (var i = 0; i < rects.Count; i++)
        {
            var name = (string?)buttons[i].Tag;
            Assert.True(buttons[i].IsEffectivelyVisible, $"{name} is hidden");
            Assert.True(rects[i].Height >= 20, $"{name} is {rects[i].Height} px high");
            Assert.True(railRect.Contains(rects[i]), $"{name} at {rects[i]} is outside the rail {railRect}");
            Assert.True(rects[i].Bottom <= settingsRect.Top, $"{name} at {rects[i]} runs under Settings at {settingsRect}");
            for (var j = i + 1; j < rects.Count; j++)
            {
                Assert.False(rects[i].Intersects(rects[j]), $"{name} overlaps {(string?)buttons[j].Tag}");
            }
        }

        // Every entry is visible without scrolling: the rail's scroller has nothing to scroll.
        var scroller = fixture.Find<ScrollViewer>("NavScroller");
        Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5,
            $"rail content {scroller.Extent.Height} px in a {scroller.Viewport.Height} px viewport");
        Screenshots.Save(fixture.Window, $"Rail_{width}x{height}");
    }

    private static Rect WindowRect(Visual visual, Visual root) =>
        new(visual.TranslatePoint(default, root)!.Value, visual.Bounds.Size);

    [AvaloniaFact]
    public void Time_axis_toggle_switches_every_graph_to_linear()
    {
        using var fixture = new Fixture();
        var cpu = fixture.Find<TimeGraph>("CpuGraph");
        var memory = fixture.CardGraph("memory");
        Assert.Equal(TimeAxisMode.Logarithmic, cpu.Axis.Mode);

        fixture.Click(fixture.Find<Button>("LinearButton"));

        Assert.Equal(TimeAxisMode.Linear, cpu.Axis.Mode);
        Assert.Equal(TimeAxisMode.Linear, memory.Axis.Mode);
        Assert.Contains("active", fixture.Find<Button>("LinearButton").Classes);
        Assert.DoesNotContain("active", fixture.Find<Button>("LogButton").Classes);
        Screenshots.Save(fixture.Window);

        fixture.Click(fixture.Find<Button>("LogButton"));
        Assert.Equal(TimeAxisMode.Logarithmic, cpu.Axis.Mode);
    }

    [AvaloniaFact]
    public void Process_table_filters_by_typing_and_sorts_by_header_click()
    {
        using var fixture = new Fixture();
        var list = fixture.Find<ListBox>("RowList");
        var table = (ProcessTableViewModel)fixture.Find<ProcessTable>("ProcessPanel").DataContext!;
        Assert.Equal("Unity Editor", table.Rows[0].Name);

        // Virtualised: far fewer containers than rows.
        var containers = list.GetRealizedContainers().Count();
        Assert.InRange(containers, 1, 40);
        Assert.True(table.Rows.Count > containers);

        fixture.Click(fixture.Find<TextBox>("FilterBox"));
        fixture.Window.KeyTextInput("fire");
        Fixture.Pump();
        Assert.Equal(["Firefox"], table.Rows.Select(r => r.Name));
        Assert.Equal("×12", table.Rows[0].CountText);
        Screenshots.Save(fixture.Window, "Process_table_filtered");

        fixture.Find<TextBox>("FilterBox").Text = "";
        Fixture.Pump();
        fixture.Click(fixture.Find<Button>("NameHeader"));
        Assert.Equal(ProcessColumn.Name, table.SortColumn);
        Assert.Equal("bash", table.Rows[0].Name); // case-insensitive: "bash" before "Bitwarden"
        Assert.Contains("sorted", fixture.Find<Button>("NameHeader").Classes);

        fixture.Click(fixture.Find<Button>("MemoryHeader"));
        Assert.Equal("Unity Editor", table.Rows[0].Name);
        Screenshots.Save(fixture.Window, "Process_table_sorted_by_memory");
    }

    [AvaloniaFact]
    public void Hover_shows_one_shared_cursor_without_reloading_data()
    {
        using var fixture = new Fixture();
        var cpu = fixture.Find<TimeGraph>("CpuGraph");
        var memory = fixture.CardGraph("memory");
        Fixture.Pump();
        var reloads = cpu.ReloadCount;

        var point = cpu.TranslatePoint(new Point(cpu.PlotRect.Width * 0.62, cpu.PlotRect.Height / 2), fixture.Window)!.Value;
        fixture.Window.MouseMove(point);
        Fixture.Pump();

        Assert.Equal(0.62, cpu.CursorModel!.X!.Value, 2);
        Assert.Same(cpu.CursorModel, memory.CursorModel);
        Assert.Equal(reloads, cpu.ReloadCount);
        Screenshots.Save(fixture.Window);

        // A new sample reloads once.
        fixture.Advance(1);
        Assert.Equal(reloads + 1, cpu.ReloadCount);
    }

    [AvaloniaFact]
    public void Graphs_before_the_first_sample_render_empty_instead_of_throwing()
    {
        // A live session may not have sampled yet when the window opens: Now is still default(DateTimeOffset).
        using var session = TestData.Session();
        var sensor = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!.Id;
        var graph = new TimeGraph { History = session.History, Sensor = sensor };
        var spark = new Sparkline { History = session.History, Sensor = sensor, Width = 72, Height = 44 };
        var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { graph, spark } } };
        graph.Height = 200;
        window.Show();
        Fixture.Pump();

        Assert.Equal(0, graph.Vertices.Count);
        Assert.True(double.IsNaN(graph.Vertices.Peak));
        Assert.Equal(0, spark.PointCount);
        window.Close();
    }

    [AvaloniaFact]
    public void Minimizing_the_window_switches_the_session_to_background_sampling()
    {
        using var fixture = new Fixture();

        fixture.Window.WindowState = WindowState.Minimized;
        Assert.False(fixture.Session.IsInteractive);

        fixture.Window.WindowState = WindowState.Normal;
        Assert.True(fixture.Session.IsInteractive);
    }

    [AvaloniaFact]
    public void Missing_sensors_render_as_dashes()
    {
        using var fixture = new Fixture(new HashSet<SensorRole>
        {
            SensorRole.GpuUtilization, SensorRole.GpuMemoryUsed, SensorRole.GpuMemoryTotal,
            SensorRole.NetworkTotalReceiveRate, SensorRole.NetworkTotalSendRate,
        });

        var gpu = fixture.Card("gpu");
        Assert.Equal(SensorFormatter.NotAvailable, ((VitalViewModel)gpu.DataContext!).Value);
        Assert.Null(fixture.CardGraph("network").Sensor);
        // Cards without a sensor explain that instead of drawing an empty graph.
        Assert.False(fixture.CardGraph("gpu").IsVisible);
        Assert.True(gpu.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "NoDataText").IsVisible);
        Screenshots.Save(fixture.Window);
    }
}
