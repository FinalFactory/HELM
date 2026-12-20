using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.Views;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.Tests;

/// <summary>
/// The Overview's card layout at the common window sizes: the CPU card on top, two rows of graph cards, the process
/// panel on the right, all inside the window without scrolling, and graphs that grow with the window. Saves a
/// screenshot per size to artifacts/ui-screenshots.
/// </summary>
public sealed class OverviewLayoutTests
{
    [AvaloniaTheory]
    [InlineData(1440, 900)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void Overview_fits_the_window_and_its_graphs_grow_with_it(int width, int height)
    {
        using var fixture = new OverviewWindow(width, height);
        fixture.Advance(3);

        var cpu = fixture.Find<TimeGraph>("CpuGraph");
        var cards = fixture.Window.GetVisualDescendants().OfType<VitalTile>().ToList();
        Assert.Equal(["memory", "gpu", "network", "disk"], cards.Select(c => ((VitalViewModel)c.DataContext!).Key));

        // Nothing scrolls or overflows: every card and the process panel end inside the window.
        foreach (var control in cards.Cast<Control>().Append(cpu).Append(fixture.Find<ProcessTable>("ProcessPanel")))
        {
            var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height),
                fixture.Window)!.Value;
            Assert.True(bottomRight.X <= width && bottomRight.Y <= height, $"{control.Name} ends at {bottomRight}");
        }

        Assert.DoesNotContain(fixture.Window.GetVisualDescendants().OfType<ScrollViewer>(),
            s => s.FindAncestorOfType<OverviewView>() is not null && s.FindAncestorOfType<ProcessTable>() is null);

        // The graphs take the space: the CPU graph is the largest, card graphs are no thin strips.
        var graphs = cards.Select(c => c.GetVisualDescendants().OfType<TimeGraph>().Single()).ToList();
        var expectedCard = (height - 200) * 0.16;
        Assert.All(graphs, g => Assert.True(g.Bounds.Height >= expectedCard,
            $"card graph is {g.Bounds.Height} px high at {width}×{height}"));
        Assert.True(cpu.Bounds.Height >= graphs.Max(g => g.Bounds.Height), $"CPU graph is {cpu.Bounds.Height} px high");
        Assert.True(cpu.Bounds.Width > width * 0.5, $"CPU graph is {cpu.Bounds.Width} px wide");
        Assert.All(graphs, g => Assert.True(g.Vertices.Count > 100, $"{g.Vertices.Count} vertices"));
        Screenshots.Save(fixture.Window, $"Overview_{width}x{height}");
    }

    /// <summary>
    /// At the smallest size the window allows (960 × 600), a small laptop window and the default size, every card
    /// still shows its value (never trimmed to an ellipsis or cut by the card), the micro label never runs under the
    /// legend, and the graphs' value and time labels never overlap each other.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(960, 600)]
    [InlineData(1100, 680)]
    [InlineData(1440, 900)]
    public void Overview_cards_keep_their_values_readable(int width, int height)
    {
        using var fixture = new OverviewWindow(width, height);
        fixture.Advance(3);

        foreach (var tile in fixture.Window.GetVisualDescendants().OfType<VitalTile>())
        {
            var key = ((VitalViewModel)tile.DataContext!).Key;
            var tileRect = WindowRect(tile, fixture.Window);
            var value = tile.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ValueText");
            Assert.True(value.IsEffectivelyVisible && value.Bounds.Height > 0, $"{key}: the value is hidden");
            Assert.False(IsTrimmed(value), $"{key}: the value is trimmed at {width}×{height}");
            var valueRect = WindowRect(value, fixture.Window);
            Assert.True(valueRect.Right <= tileRect.Right + 0.5,
                $"{key}: the value ends at {valueRect.Right}, the card at {tileRect.Right}");

            var label = tile.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "LabelText");
            var legend = tile.GetVisualDescendants().OfType<Control>().Single(t => t.Name == "Legend");
            var legendHost = tile.GetVisualDescendants().OfType<FitOrHide>().Single(t => t.Name == "LegendHost");
            if (legendHost.IsEffectivelyVisible && legendHost.IsShowing)
            {
                var legendRect = WindowRect(legend, fixture.Window);
                Assert.True(legendRect.Right <= tileRect.Right + 0.5, $"{key}: the legend overflows the card");
                Assert.False(WindowRect(label, fixture.Window).Intersects(legendRect),
                    $"{key}: the label runs under the legend");
            }

            AssertLabelsApart(tile.GetVisualDescendants().OfType<TimeGraph>().Single(), key);
        }

        var cpuLabel = WindowRect(fixture.Find<TextBlock>("CpuLabelText"), fixture.Window);
        foreach (var control in new Control[] { fixture.Find<TextBlock>("TimeAxisText"), fixture.Find<Button>("LogButton") })
        {
            if (control.IsEffectivelyVisible && control.Bounds.Width > 0)
            {
                Assert.False(cpuLabel.Intersects(WindowRect(control, fixture.Window)), $"CPU label overlaps {control.Name}");
            }
        }

        Assert.False(IsTrimmed(fixture.Find<TextBlock>("CpuValueText")));
        AssertLabelsApart(fixture.Find<TimeGraph>("CpuGraph"), "cpu");
        Screenshots.Save(fixture.Window, $"Overview_cards_{width}x{height}");
    }

    private static void AssertLabelsApart(TimeGraph graph, string name)
    {
        var labels = graph.DrawnLabels;
        Assert.NotEmpty(labels);
        for (var i = 0; i < labels.Count; i++)
        {
            Assert.True(labels[i].Left >= -0.5 && labels[i].Right <= graph.Bounds.Width + 0.5,
                $"{name}: label {labels[i]} leaves the graph ({graph.Bounds.Width} px)");
            for (var j = i + 1; j < labels.Count; j++)
            {
                Assert.False(labels[i].Intersects(labels[j]), $"{name}: labels {labels[i]} and {labels[j]} overlap");
            }
        }
    }

    private static bool IsTrimmed(TextBlock text) => text.TextLayout.TextLines.Any(static l => l.HasCollapsed);

    private static Rect WindowRect(Visual visual, Visual root)
    {
        var topLeft = visual.TranslatePoint(default, root)!.Value;
        var bottomRight = visual.TranslatePoint(new Point(visual.Bounds.Width, visual.Bounds.Height), root)!.Value;
        return new Rect(topLeft, bottomRight);
    }

    [AvaloniaFact]
    public void Overview_without_a_gpu_explains_the_empty_card()
    {
        using var fixture = new OverviewWindow(1440, 900, new HashSet<SensorRole>
        {
            SensorRole.GpuUtilization, SensorRole.GpuMemoryUsed, SensorRole.GpuMemoryTotal, SensorRole.GpuTemperature,
        });
        fixture.Advance(2);

        var gpu = fixture.Window.GetVisualDescendants().OfType<VitalTile>()
            .Single(t => ((VitalViewModel)t.DataContext!).Key == "gpu");
        Assert.False(gpu.GetVisualDescendants().OfType<TimeGraph>().Single().IsVisible);
        var text = gpu.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "NoDataText");
        Assert.True(text.IsEffectivelyVisible);
        Assert.Contains("GPU", text.Text, StringComparison.Ordinal);
        Screenshots.Save(fixture.Window, "Overview_no_gpu");
    }

    /// <summary>
    /// The user-visible regression, as two frames one second apart: the same history drawn at T and T + 1 s. The test
    /// compares the vertices (older ones keep their values and slide by the axis mapping only); the two screenshots
    /// show the line keeping its shape.
    /// </summary>
    [AvaloniaFact]
    public void A_graph_one_second_later_keeps_its_shape()
    {
        var sensor = new SensorId("test/value");
        var time = new ManualTimeProvider(TestData.Start - TimeSpan.FromHours(3));
        using var store = new HistoryStore(new HistoryStoreOptions { TimeProvider = time });
        var random = new Random(42);
        var level = 40.0;
        for (var i = 0; i < 3 * 3600; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            level = Math.Clamp(level + (random.NextDouble() - 0.5) * 8, 2, 98);
            store.Record(time.GetUtcNow(), [sensor], [level + (random.NextDouble() - 0.5) * 6]);
        }

        var graph = new TimeGraph
        {
            History = store, Sensor = sensor, Now = time.GetUtcNow(), Maximum = 100,
            Axis = new TimeAxis(TimeSpan.FromHours(3), TimeSpan.FromSeconds(30), TimeAxisMode.Logarithmic),
        };
        var window = new Window
        {
            Width = 900, Height = 260, Content = graph, Background = Avalonia.Media.Brushes.Black,
        };
        window.Show();
        Pump();
        var before = Snapshot(graph.Vertices);
        Screenshots.Save(window, "Graph_stability_T");

        time.Advance(TimeSpan.FromSeconds(1));
        store.Record(time.GetUtcNow(), [sensor], [level]);
        graph.Now = time.GetUtcNow();
        Pump();
        Screenshots.Save(window, "Graph_stability_T_plus_1s");

        var matched = 0;
        var newest = before[^1].Start;
        for (var i = 0; i < graph.Vertices.Count; i++)
        {
            var vertex = graph.Vertices[i];
            if (vertex.Start + vertex.Length > newest || !before.TryGetValue(vertex.Start, vertex.Length, out var old))
            {
                continue;
            }

            matched++;
            Assert.Equal(old.Average, vertex.Average);
            Assert.Equal(old.Min, vertex.Min);
            Assert.Equal(old.Max, vertex.Max);
            Assert.Equal(graph.Axis.ToX((graph.Now - vertex.Time).TotalSeconds), vertex.X, 12);
        }

        Assert.True(matched > before.Count * 0.9, $"{matched} of {before.Count} vertices kept");
        window.Close();
    }

    private static VertexSet Snapshot(HistoryVertices vertices) =>
        new([.. Enumerable.Range(0, vertices.Count).Select(i => vertices[i])]);

    private sealed class VertexSet(List<GraphVertex> vertices)
    {
        private readonly Dictionary<(DateTimeOffset, TimeSpan), GraphVertex> _byGroup =
            vertices.ToDictionary(static v => (v.Start, v.Length));

        public int Count => vertices.Count;

        public GraphVertex this[Index index] => vertices[index];

        public bool TryGetValue(DateTimeOffset start, TimeSpan length, out GraphVertex vertex) =>
            _byGroup.TryGetValue((start, length), out vertex);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class OverviewWindow : IDisposable
    {
        public OverviewWindow(int width, int height, IReadOnlySet<SensorRole>? missing = null)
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

        public T Find<T>(string name)
            where T : Control =>
            Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ??
            throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");

        public void Advance(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                Session.Tick();
            }

            Pump();
        }

        public void Dispose()
        {
            Window.Close();
            ViewModel.Dispose();
            Session.Dispose();
        }
    }
}
