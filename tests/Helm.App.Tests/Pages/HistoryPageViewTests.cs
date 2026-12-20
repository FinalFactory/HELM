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
using Helm.App.ViewModels.Pages;
using Helm.App.Views;
using Helm.App.Views.History;

namespace Helm.App.Tests.Pages;

/// <summary>
/// The History page in the real window on the headless Skia renderer, driven by the mouse and keyboard. Every test
/// saves a frame to artifacts/ui-screenshots for visual review.
/// </summary>
public sealed class HistoryPageViewTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(Func<FakeSession, HistoryTestSession>? wrap = null)
        {
            Time = new ManualTimeProvider(TestData.Start);
            Fake = TestData.Session(Time);
            Session = wrap?.Invoke(Fake) ?? new HistoryTestSession(Fake);
            ViewModel = new MainViewModel(Session);
            Window = new MainWindow(ViewModel) { Width = 1440, Height = 900 };
            Window.Show();
            ViewModel.Navigate("history");
            Pump();
            Advance(3);
        }

        public ManualTimeProvider Time { get; }
        public FakeSession Fake { get; }
        public HistoryTestSession Session { get; }
        public MainViewModel ViewModel { get; }
        public MainWindow Window { get; }

        public HistoryPageViewModel Page => (HistoryPageViewModel)ViewModel.CurrentPage!;

        public T Find<T>(string name)
            where T : Control =>
            Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ??
            throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");

        public IReadOnlyList<T> All<T>()
            where T : Control => [.. Window.GetVisualDescendants().OfType<T>()];

        /// <summary>A point on the first graph's plot at <paramref name="x"/> (0–1), in window coordinates.</summary>
        public Point OnGraph(double x, int graph = 0, double y = 0.5)
        {
            var overlay = All<HistoryOverlay>()[graph];
            return overlay.TranslatePoint(new Point(overlay.Bounds.Width * x, overlay.Bounds.Height * y), Window)!.Value;
        }

        public void Click(Point point)
        {
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Pump();
        }

        public void Click(Control control) => Click(control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value);

        public void Drag(Point from, Point to)
        {
            Window.MouseMove(from);
            Window.MouseDown(from, MouseButton.Left);
            for (var i = 1; i <= 4; i++)
            {
                Window.MouseMove(new Point(from.X + (to.X - from.X) * i / 4, from.Y + (to.Y - from.Y) * i / 4),
                    RawInputModifiers.LeftMouseButton);
            }

            Window.MouseUp(to, MouseButton.Left);
            Pump();
        }

        public void Advance(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                Fake.Tick();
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
    public void History_default()
    {
        using var fixture = new Fixture();

        var graphs = fixture.All<TimeGraph>();
        Assert.Equal(5, graphs.Count);
        Assert.All(graphs, static g => Assert.True(g.Bounds.Height >= 80, $"graph is {g.Bounds.Height} px high"));
        Assert.All(graphs, static g => Assert.True(g.Columns.Count > 400, $"{g.Columns.Count} columns"));

        // One shared axis: every graph has the same plot width and the overlays cover exactly the plots.
        var overlays = fixture.All<HistoryOverlay>();
        for (var i = 0; i < graphs.Count; i++)
        {
            Assert.Equal(graphs[i].PlotRect.Width, overlays[i].Bounds.Width, 0.5);
            Assert.Equal(graphs[i].PlotRect.Height, overlays[i].Bounds.Height, 0.5);
            Assert.Equal(graphs[0].PlotRect.Width, graphs[i].PlotRect.Width, 0.5);
        }

        var labels = fixture.Find<HistoryTimeLabels>("TimeLabels");
        Assert.Equal(overlays[0].Bounds.Width, labels.Bounds.Width, 0.5);
        Assert.Equal("24 h", labels.LabelTexts[0]);
        Assert.Equal("now", labels.LabelTexts[^1]);
        Assert.True(fixture.Find<StackPanel>("PinHint").IsVisible);
        AssertInsideWindow(fixture, fixture.Find<StackPanel>("PinHint"));

        Screenshots.Save(fixture.Window);
    }

    [AvaloniaFact]
    public void History_pinned_moment()
    {
        using var fixture = new Fixture();

        fixture.Click(fixture.OnGraph(0.6));

        var pin = fixture.Page.PinA;
        Assert.NotNull(pin);
        Assert.False(fixture.Find<StackPanel>("PinHint").IsVisible);
        Assert.True(fixture.Find<ContentControl>("MomentA").IsVisible);
        Assert.False(fixture.Find<ContentControl>("MomentB").IsEffectivelyVisible);
        Assert.Equal(Helm.App.DesignData.FakeProcessHistory.TopN, pin.Processes.Count);

        // The pin sits where the click was: its time maps back to the same x on the shared axis.
        var expected = fixture.Page.Timeline.TimeAt(0.6);
        Assert.InRange(Math.Abs((pin.Time - expected).TotalSeconds), 0, Math.Max(1, (fixture.Page.Timeline.Now - expected).TotalSeconds * 0.01));
        Assert.All(fixture.All<HistoryOverlay>(), static o => Assert.True(o.RenderCount > 0));

        Screenshots.Save(fixture.Window);
    }

    [AvaloniaFact]
    public void History_compare_two_moments()
    {
        using var fixture = new Fixture();

        fixture.Click(fixture.OnGraph(0.35));
        fixture.Click(fixture.OnGraph(0.85, graph: 2));

        Assert.True(fixture.Page.IsComparing);
        Assert.True(fixture.Find<ContentControl>("MomentB").IsEffectivelyVisible);
        Assert.True(fixture.Page.PinA!.Time < fixture.Page.PinB!.Time);
        AssertInsideWindow(fixture, fixture.Find<ContentControl>("MomentB"));

        // The graphs shrink to make room for both moments but keep a readable width.
        Assert.True(fixture.All<TimeGraph>()[0].Bounds.Width > 500);

        Screenshots.Save(fixture.Window);
    }

    [AvaloniaFact]
    public void History_selected_range()
    {
        using var fixture = new Fixture();

        fixture.Drag(fixture.OnGraph(0.70), fixture.OnGraph(0.80, graph: 1));

        Assert.True(fixture.Page.HasSelection);
        Assert.Null(fixture.Page.PinA);
        Assert.True(fixture.Find<Button>("ZoomButton").IsVisible);

        Screenshots.Save(fixture.Window);
    }

    [AvaloniaFact]
    public void History_zoomed_range()
    {
        using var fixture = new Fixture();
        fixture.Drag(fixture.OnGraph(0.70), fixture.OnGraph(0.80));
        var start = fixture.Page.Timeline.Marks.SelectionStart!.Value;
        var end = fixture.Page.Timeline.Marks.SelectionEnd!.Value;
        var reloads = fixture.All<TimeGraph>()[0].ReloadCount;

        fixture.Click(fixture.Find<Button>("ZoomButton"));

        Assert.True(fixture.Page.IsZoomed);
        Assert.Equal(end, fixture.Page.Timeline.Now);
        Assert.Equal(end - start, fixture.Page.Timeline.Axis.Span);
        Assert.True(fixture.Find<Button>("ZoomOutButton").IsVisible);
        Assert.False(fixture.Find<Button>("LogButton").IsEffectivelyEnabled);
        Assert.All(fixture.All<TimeGraph>(), static g => Assert.Null(g.AccentBrush)); // the edge is not "now"

        // Zoomed, labels are clock times, and new samples do not reload the fixed range.
        var labels = fixture.Find<HistoryTimeLabels>("TimeLabels").LabelTexts;
        Assert.Equal(Formatting.ValueFormatter.FormatClock(start), labels[0]);
        Assert.Equal(Formatting.ValueFormatter.FormatClock(end), labels[^1]);
        var graph = fixture.All<TimeGraph>()[0];
        Assert.True(graph.ReloadCount > reloads);
        reloads = graph.ReloadCount;
        fixture.Advance(2);
        Assert.Equal(reloads, graph.ReloadCount);

        Screenshots.Save(fixture.Window);

        // Esc (with the page focused by the click) returns to live.
        fixture.Click(fixture.OnGraph(0.5));
        fixture.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        fixture.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Fixture.Pump();
        Assert.False(fixture.Page.IsZoomed);
        Assert.All(fixture.All<TimeGraph>(), static g => Assert.NotNull(g.AccentBrush));
    }

    [AvaloniaFact]
    public void History_sensor_picker()
    {
        using var fixture = new Fixture();

        fixture.Click(fixture.Find<Button>("SensorsButton"));
        Assert.True(fixture.Find<DockPanel>("PickerPanel").IsVisible);
        var list = fixture.Find<ListBox>("PickerList");
        Assert.True(list.ItemCount > 100);

        // Virtualised: only the visible rows exist.
        var realized = list.GetRealizedContainers().Count();
        Assert.InRange(realized, 5, 60);
        AssertInsideWindow(fixture, list);

        // Clicking a row adds its graph.
        var row = list.GetRealizedContainers().OfType<ListBoxItem>().ElementAt(1);
        fixture.Click(row);
        Assert.Equal(6, fixture.All<TimeGraph>().Count);

        Screenshots.Save(fixture.Window);
    }

    [AvaloniaFact]
    public void History_shows_gaps_where_helm_was_not_running()
    {
        // HELM "was not running" from 3 h to 1 h ago.
        using var fixture = new Fixture(fake => new HistoryTestSession(fake,
            new GappedHistory(fake.History, TestData.Start.AddHours(-3), TestData.Start.AddHours(-1))));

        var graph = fixture.All<TimeGraph>()[0];
        var axis = fixture.Page.Timeline.Axis;
        var inGap = graph.Columns.IndexAt(axis.ToX(TimeSpan.FromHours(2)));
        var before = graph.Columns.IndexAt(axis.ToX(TimeSpan.FromHours(5)));
        Assert.True(double.IsNaN(graph.Columns.Average[inGap]));
        Assert.False(double.IsNaN(graph.Columns.Average[before]));

        fixture.Click(fixture.OnGraph(axis.ToX(TimeSpan.FromHours(2))));
        Assert.All(fixture.Page.PinA!.Values, static v => Assert.Equal(Core.Sensors.SensorFormatter.NotAvailable, v.Text));

        Screenshots.Save(fixture.Window);
    }

    private static void AssertInsideWindow(Fixture fixture, Control control)
    {
        var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height),
            fixture.Window)!.Value;
        Assert.True(bottomRight.X <= fixture.Window.Width + 0.5 && bottomRight.Y <= fixture.Window.Height + 0.5,
            $"{control.Name} ends at {bottomRight}");
    }
}
