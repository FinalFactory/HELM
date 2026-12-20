using Avalonia.Headless.XUnit;
using Helm.App.DesignData;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.ViewModels.History;
using Helm.App.ViewModels.Pages;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

/// <summary>History page view model: default graphs, span and axis, pin, compare, range zoom and the sensor picker.</summary>
public sealed class HistoryPageViewModelTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(IReadOnlySet<SensorRole>? missing = null, bool noProcessHistory = false)
        {
            Time = new ManualTimeProvider(TestData.Start);
            Fake = TestData.Session(Time, missing);
            Session = new HistoryTestSession(Fake, processHistory: noProcessHistory ? EmptyProcessHistory.Instance : null);
            Page = new HistoryPageViewModel(Session, TestData.Inline);
            Page.SetActive(true);
        }

        public ManualTimeProvider Time { get; }
        public FakeSession Fake { get; }
        public HistoryTestSession Session { get; }
        public HistoryPageViewModel Page { get; }

        public void Advance(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                Fake.Tick();
            }
        }

        public SensorId Sensor(SensorRole role) => Fake.Latest.Catalog.FindFirst(role)!.Id;

        public void Dispose()
        {
            Page.Dispose();
            Session.Dispose();
        }
    }

    [AvaloniaFact]
    public void Default_graphs_are_cpu_memory_gpu_network_and_disk()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;

        Assert.Equal(["CPU · TOTAL", "MEMORY · USED", "NVIDIA GEFORCE RTX 4090 · GPU", "NETWORK · RECEIVE",
            "STORAGE · READ"], page.Graphs.Select(static g => g.Title));
        Assert.Equal(fixture.Sensor(SensorRole.CpuTotalUtilization), page.Graphs[0].Sensor);
        Assert.Equal(MetricPalette.DefaultCpu, page.Graphs[0].Color);
        Assert.Equal(MetricPalette.DefaultMemory, page.Graphs[1].Color);
        Assert.Equal(MetricPalette.DefaultGpu, page.Graphs[2].Color);
        Assert.Equal(MetricPalette.DefaultNetwork, page.Graphs[3].Color);
        Assert.Equal(MetricPalette.DefaultDisk, page.Graphs[4].Color);
        Assert.Equal(100, page.Graphs[0].Maximum);
        Assert.Equal(SyntheticSignals.MemoryTotalBytes, page.Graphs[1].Maximum);
        Assert.True(double.IsNaN(page.Graphs[3].Maximum));
        Assert.All(page.Graphs, static g => Assert.NotEqual(Core.Sensors.SensorFormatter.NotAvailable, g.ValueText));
        Assert.Equal(TestData.Start, page.Timeline.Now);
        Assert.True(page.HasNoPin);
        Assert.False(page.HasNoGraphs);
    }

    [AvaloniaFact]
    public void A_platform_without_a_gpu_gets_no_empty_gpu_graph()
    {
        using var fixture = new Fixture(new HashSet<SensorRole> { SensorRole.GpuUtilization });

        Assert.Equal(4, fixture.Page.Graphs.Count);
        Assert.DoesNotContain(fixture.Page.Graphs, static g => g.Title.Contains("GPU", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Span_and_log_toggle_set_the_shared_axis()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        Assert.Equal(TimeSpan.FromHours(24), page.Timeline.Axis.Span);
        Assert.Equal(TimeAxisMode.Logarithmic, page.Timeline.Axis.Mode);
        Assert.Equal("last 24 h · log time", page.RangeText);

        page.SetSpanCommand.Execute(HistorySpan.Hour);
        Assert.Equal(TimeSpan.FromHours(1), page.Timeline.Axis.Span);
        Assert.True(page.IsHourSpan);

        page.SetLinearCommand.Execute(null);
        Assert.Equal(TimeAxisMode.Linear, page.Timeline.Axis.Mode);
        Assert.Equal("last 1 h · linear time", page.RangeText);

        page.SetSpanCommand.Execute(HistorySpan.Max);
        Assert.Equal(page.MaxRetained, page.Timeline.Axis.Span);
        Assert.Equal(TimeSpan.FromHours(24), page.MaxRetained);
        Assert.Equal("Max", page.MaxLabel);
    }

    [AvaloniaFact]
    public void The_right_edge_follows_new_samples_while_live()
    {
        using var fixture = new Fixture();
        fixture.Advance(3);

        Assert.Equal(TestData.Start.AddSeconds(3), fixture.Page.Timeline.Now);
    }

    [AvaloniaFact]
    public void Pinning_a_moment_shows_values_and_top_processes_then()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        var moment = TestData.Start.AddMinutes(-20);

        page.Timeline.Marks.Pin(moment);

        var pin = Assert.IsType<MomentViewModel>(page.PinA);
        Assert.Equal("A", pin.Label);
        Assert.Equal(moment, pin.Time);
        Assert.Equal("20 min ago", pin.AgeText);
        Assert.Equal("TOP PROCESSES AT " + pin.TimeText, pin.ProcessTitle);
        Assert.Equal(5, pin.Values.Count);
        Assert.All(pin.Values, static v => Assert.NotEqual(Core.Sensors.SensorFormatter.NotAvailable, v.Text));
        Assert.Equal(Helm.App.DesignData.FakeProcessHistory.TopN, pin.Processes.Count);
        Assert.Equal("Unity Editor", pin.Processes[0].Name);
        Assert.Equal(1, pin.Processes[0].CpuFraction);
        Assert.True(pin.HasProcesses);

        // The CPU of the top processes adds up to at most the machine's CPU then.
        var top = fixture.Session.ProcessHistory.GetTop(moment, 10);
        Assert.InRange(top.Sum(static e => e.CpuPercent), 1, 100);

        Assert.Null(page.PinB);
        Assert.False(page.IsComparing);
        Assert.False(page.HasNoPin);
        Assert.All(page.Graphs, static g => Assert.True(g.HasPins));
        Assert.Equal(pin.Values[0].Text, page.Graphs[0].PinAText);
        Assert.Null(page.Graphs[0].PinBText);
    }

    [AvaloniaFact]
    public void A_second_pin_compares_and_a_third_starts_over()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        var marks = page.Timeline.Marks;

        marks.Pin(TestData.Start.AddHours(-4));
        marks.Pin(TestData.Start.AddMinutes(-2));

        Assert.True(page.IsComparing);
        Assert.Equal("4 h ago", page.PinA!.AgeText);
        Assert.Equal("2 min ago", page.PinB!.AgeText);
        Assert.Equal(page.PinB.Values[0].Text, page.Graphs[0].PinBText);
        Assert.NotEqual(page.PinA.Processes[0].CpuText, page.PinB.Processes[0].CpuText);

        marks.Pin(TestData.Start.AddMinutes(-1));
        Assert.False(page.IsComparing);
        Assert.Equal(TestData.Start.AddMinutes(-1), page.PinA!.Time);

        page.PinA.UnpinCommand.Execute(null);
        Assert.True(page.HasNoPin);
        Assert.All(page.Graphs, static g => Assert.False(g.HasPins));
    }

    [AvaloniaFact]
    public void Unpinning_a_promotes_b()
    {
        using var fixture = new Fixture();
        var marks = fixture.Page.Timeline.Marks;
        marks.Pin(TestData.Start.AddMinutes(-10));
        marks.Pin(TestData.Start.AddMinutes(-5));

        fixture.Page.PinA!.UnpinCommand.Execute(null);

        Assert.Equal(TestData.Start.AddMinutes(-5), fixture.Page.PinA!.Time);
        Assert.Null(fixture.Page.PinB);
    }

    [AvaloniaFact]
    public void Without_process_history_the_moment_says_why()
    {
        using var fixture = new Fixture(noProcessHistory: true);
        fixture.Page.Timeline.Marks.Pin(TestData.Start.AddMinutes(-5));

        var pin = fixture.Page.PinA!;
        Assert.Empty(pin.Processes);
        Assert.False(pin.HasProcesses);
        Assert.Contains("Per-process history is off", pin.ProcessMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void A_moment_without_recorded_processes_says_so()
    {
        using var fixture = new Fixture();
        fixture.Page.Timeline.Marks.Pin(TestData.Start.AddDays(-3));

        Assert.Empty(fixture.Page.PinA!.Processes);
        Assert.Contains("No process", fixture.Page.PinA.ProcessMessage, StringComparison.Ordinal);
        Assert.All(fixture.Page.PinA.Values, static v => Assert.Equal(Core.Sensors.SensorFormatter.NotAvailable, v.Text));
    }

    [AvaloniaFact]
    public void A_selected_range_zooms_in_with_linear_time_and_esc_returns()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        var from = TestData.Start.AddMinutes(-30);
        var to = TestData.Start.AddMinutes(-20);

        page.Timeline.Marks.Preview(to, from);
        Assert.False(page.HasSelection);
        page.Timeline.Marks.Select(to, from);
        Assert.True(page.HasSelection);
        Assert.Equal("selected " + ValueFormatterClock(from) + " – " + ValueFormatterClock(to), page.SelectionText);

        page.ZoomToSelectionCommand.Execute(null);

        Assert.True(page.IsZoomed);
        Assert.False(page.IsLive);
        Assert.False(page.HasSelection);
        Assert.Equal(TimeAxisMode.Linear, page.Timeline.Axis.Mode);
        Assert.Equal(TimeSpan.FromMinutes(10), page.Timeline.Axis.Span);
        Assert.Equal(to, page.Timeline.Now);
        Assert.EndsWith("· linear time", page.RangeText, StringComparison.Ordinal);

        // A zoomed range is fixed: new samples do not move it.
        fixture.Advance(2);
        Assert.Equal(to, page.Timeline.Now);

        page.EscapeCommand.Execute(null);
        Assert.False(page.IsZoomed);
        Assert.Equal(TimeAxisMode.Logarithmic, page.Timeline.Axis.Mode);
        Assert.Equal(TimeSpan.FromHours(24), page.Timeline.Axis.Span);
        Assert.Equal(TestData.Start.AddSeconds(2), page.Timeline.Now);
    }

    [AvaloniaFact]
    public void A_tiny_range_zooms_to_the_minimum_around_its_middle()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        var middle = TestData.Start.AddMinutes(-5);
        page.Timeline.Marks.Select(middle.AddSeconds(-2), middle.AddSeconds(2));

        page.ZoomToSelectionCommand.Execute(null);

        Assert.Equal(HistoryPageViewModel.MinimumZoom, page.Timeline.Axis.Span);
        Assert.Equal(middle + HistoryPageViewModel.MinimumZoom / 2, page.Timeline.Now);
    }

    [AvaloniaFact]
    public void Escape_drops_the_selection_first_then_the_pins()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        page.Timeline.Marks.Pin(TestData.Start.AddMinutes(-3));
        page.Timeline.Marks.Select(TestData.Start.AddMinutes(-9), TestData.Start.AddMinutes(-8));

        page.EscapeCommand.Execute(null);
        Assert.False(page.HasSelection);
        Assert.NotNull(page.PinA);

        page.EscapeCommand.Execute(null);
        Assert.Null(page.PinA);
    }

    [AvaloniaFact]
    public void The_picker_lists_every_sensor_with_history_and_toggles_graphs()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;

        page.TogglePickerCommand.Execute(null);
        Assert.True(page.IsPickerOpen);
        Assert.False(page.IsMomentPanelVisible);

        var catalog = fixture.Fake.Latest.Catalog;
        Assert.Equal(catalog.Sensors.Count, page.Picker.Items.Count);
        Assert.Equal(5, page.Picker.Items.Count(static o => o.IsShown));

        // Platform-specific sensors appear like any other (here the PSI-like CPU pressure).
        page.Picker.FilterText = "pressure";
        Assert.Contains(page.Picker.Items, static o => o.Title == "CPU · Pressure (some)");
        Assert.All(page.Picker.Items, static o => Assert.Contains("ressure", o.Title, StringComparison.Ordinal));
        Assert.EndsWith(" of " + catalog.Sensors.Count, page.Picker.CountText, StringComparison.Ordinal);

        var pressure = page.Picker.Items.First(static o => o.Title == "CPU · Pressure (some)");
        pressure.ToggleCommand.Execute(null);
        Assert.Equal(6, page.Graphs.Count);
        Assert.True(pressure.IsShown);
        Assert.Equal("CPU · PRESSURE (SOME)", page.Graphs[^1].Title);
        Assert.Equal(100, page.Graphs[^1].Maximum);

        pressure.ToggleCommand.Execute(null);
        Assert.Equal(5, page.Graphs.Count);
        Assert.False(pressure.IsShown);

        page.EscapeCommand.Execute(null);
        Assert.False(page.IsPickerOpen);
    }

    [AvaloniaFact]
    public void At_most_eight_graphs_and_removing_one_frees_a_place()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        page.TogglePickerCommand.Execute(null);
        foreach (var option in page.Picker.Items.Where(static o => !o.IsShown).Take(5))
        {
            option.ToggleCommand.Execute(null);
        }

        Assert.Equal(HistoryPageViewModel.MaxGraphs, page.Graphs.Count);
        Assert.False(page.CanAddGraph);

        page.Graphs[0].RemoveCommand.Execute(null);
        Assert.Equal(HistoryPageViewModel.MaxGraphs - 1, page.Graphs.Count);
        Assert.True(page.CanAddGraph);
    }

    [AvaloniaFact]
    public void Removing_every_graph_shows_the_empty_state()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        while (page.Graphs.Count > 0)
        {
            page.Graphs[0].RemoveCommand.Execute(null);
        }

        Assert.True(page.HasNoGraphs);
    }

    [AvaloniaFact]
    public void On_demand_sensors_are_requested_only_while_the_page_is_visible()
    {
        using var fixture = new Fixture();
        var page = fixture.Page;
        var power = fixture.Fake.Latest.Catalog.Sensors.First(static s => s.Cost == SensorCost.High);
        page.TogglePickerCommand.Execute(null);
        var option = page.Picker.Items.Single(o => o.Id == power.Id);
        Assert.EndsWith("on demand", option.Detail, StringComparison.Ordinal);

        option.ToggleCommand.Execute(null);
        fixture.Advance(1);
        Assert.True(fixture.Fake.Latest.Get(power.Id).IsAvailable);

        page.SetActive(false);
        fixture.Advance(1);
        Assert.False(fixture.Fake.Latest.Get(power.Id).IsAvailable);
    }

    [AvaloniaFact]
    public void Samples_are_coalesced_into_one_update()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        var queued = new List<Action>();
        using var page = new HistoryPageViewModel(session, queued.Add);
        page.SetActive(true); // a hidden page skips samples

        for (var i = 0; i < 5; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            session.Tick();
        }

        Assert.Single(queued);
        queued[0]();
        Assert.Equal(TestData.Start.AddSeconds(5), page.Timeline.Now);
    }

    private static string ValueFormatterClock(DateTimeOffset time) => Formatting.ValueFormatter.FormatClock(time);
}
