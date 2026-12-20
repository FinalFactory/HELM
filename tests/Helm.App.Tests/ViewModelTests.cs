using System.Collections.Concurrent;
using Helm.App.DesignData;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests;

public sealed class OverviewViewModelTests
{
    [Fact]
    public void Cards_show_the_session_values_through_the_formatter()
    {
        using var session = TestData.Session();
        using var overview = new OverviewViewModel(session, TestData.Inline);

        // The CPU is the card on top; the other vitals are graph cards below it, in the order of the settings.
        Assert.True(overview.ShowCpu);
        Assert.Equal(["MEMORY", "GPU", "NETWORK", "DISK"], overview.Cards.Select(v => v.Label));
        Assert.Equal(2, overview.CardColumns);
        var cpu = ValueFormatter.Default.Format(SyntheticSignals.Cpu(0), SensorUnit.Percent);
        Assert.Equal(cpu.Number, overview.CpuValue);
        Assert.Equal("%", overview.CpuUnit);

        var memory = overview.Cards.Single(v => v.Key == "memory");
        Assert.Equal(" / 64.0 GiB", memory.Suffix);
        Assert.EndsWith("in use", memory.Sub, StringComparison.Ordinal);
        Assert.Equal(SyntheticSignals.MemoryTotalBytes, memory.Maximum);
        Assert.Equal(overview.MemorySensor, memory.Sensor);

        // Download is the headline and the main line, upload the thinner second line.
        var networkCard = overview.Cards.Single(v => v.Key == "network");
        Assert.Equal(overview.NetworkValue, networkCard.Value);
        Assert.NotNull(networkCard.SecondarySensor);
        Assert.StartsWith("↑ ", networkCard.Sub, StringComparison.Ordinal);
        Assert.True(networkCard.HasLegend);

        var gpu = overview.Cards.Single(v => v.Key == "gpu");
        Assert.NotNull(gpu.Sensor);
        Assert.Equal(100, gpu.Maximum);
        Assert.Contains("VRAM · ", gpu.Sub, StringComparison.Ordinal);
        var disk = overview.Cards.Single(v => v.Key == "disk");
        Assert.NotNull(disk.Sensor);
        Assert.NotNull(disk.SecondarySensor);
        Assert.All(overview.Cards, static c => Assert.True(c.HasData));

        var network = ValueFormatter.Default.FormatNetworkRate(SyntheticSignals.NetworkMbit(0) * 1e6 / 8);
        Assert.Equal(network.Number, overview.NetworkValue);
        Assert.Equal("Mbit/s", overview.NetworkUnit);
        Assert.StartsWith("32 threads · ", overview.CpuDetail, StringComparison.Ordinal);
        Assert.Equal(32, overview.CoreLoads.Count);
        Assert.Equal("/ 64.0 GiB", overview.MemoryTotalText);
        Assert.Equal(SyntheticSignals.MemoryTotalBytes, overview.MemoryMaximum);
        Assert.Equal(TestData.Start, overview.Now);
        Assert.NotNull(overview.CpuSensor);
    }

    [Fact]
    public void Missing_sensors_show_a_dash_never_a_zero()
    {
        using var session = TestData.Session(missing: new HashSet<SensorRole>
        {
            SensorRole.GpuUtilization, SensorRole.GpuMemoryUsed, SensorRole.GpuMemoryTotal,
            SensorRole.CpuPackageTemperature, SensorRole.DiskTotalWriteRate, SensorRole.MemoryTotal,
        });
        using var overview = new OverviewViewModel(session, TestData.Inline);

        var gpu = overview.Cards.Single(v => v.Key == "gpu");
        Assert.Equal(SensorFormatter.NotAvailable, gpu.Value);
        Assert.Equal("", gpu.Unit);
        Assert.Equal("— / — VRAM · —", gpu.Sub);
        Assert.Null(gpu.Sensor);
        // No GPU: the card explains instead of drawing an empty graph.
        Assert.False(gpu.HasData);
        Assert.False(string.IsNullOrWhiteSpace(gpu.EmptyText));

        Assert.EndsWith("· —", overview.CpuDetail, StringComparison.Ordinal);
        var disk = overview.Cards.Single(v => v.Key == "disk");
        Assert.Equal(SensorFormatter.NotAvailable, disk.Value); // read + write is unknown when write is unknown
        Assert.EndsWith("write —", disk.Sub, StringComparison.Ordinal);
        Assert.NotNull(disk.Sensor); // reads still draw
        Assert.Null(disk.SecondarySensor);

        Assert.Equal("/ —", overview.MemoryTotalText);
        Assert.True(double.IsNaN(overview.MemoryMaximum));
        var memory = overview.Cards.Single(v => v.Key == "memory");
        Assert.Equal(SensorFormatter.NotAvailable, memory.Sub);
        Assert.Equal("", memory.Suffix);
        Assert.True(double.IsNaN(memory.Maximum));
    }

    [Fact]
    public void Unit_settings_switch_the_display_live()
    {
        using var session = TestData.Session();
        using var overview = new OverviewViewModel(session, TestData.Inline);
        Assert.Equal("Mbit/s", overview.NetworkUnit);

        var settings = session.Settings;
        settings.Display.NetworkUnit = NetworkUnit.BytesPerSecond;
        settings.Display.TemperatureUnit = TemperatureUnit.Fahrenheit;
        session.ApplySettings(settings);

        Assert.EndsWith("B/s", overview.NetworkUnit, StringComparison.Ordinal);
        Assert.EndsWith("°F", overview.CpuDetail, StringComparison.Ordinal);
    }

    [Fact]
    public void Cards_follow_the_order_in_the_settings()
    {
        var settings = new HelmSettings();
        settings.Display.OverviewTiles = ["disk", "cpu", "unknown", "memory"];
        using var session = TestData.Session(settings: settings);
        using var overview = new OverviewViewModel(session, TestData.Inline);

        Assert.True(overview.ShowCpu);
        Assert.Equal(["disk", "memory"], overview.Cards.Select(v => v.Key));
        Assert.Equal((1, 1, 1), (overview.CardsRow, overview.CardsRowSpan, overview.CpuRowSpan));
    }

    [Fact]
    public void Without_the_cpu_the_cards_take_the_whole_height_and_a_single_card_the_whole_width()
    {
        var settings = new HelmSettings();
        settings.Display.OverviewTiles = ["network"];
        using var session = TestData.Session(settings: settings);
        using var overview = new OverviewViewModel(session, TestData.Inline);

        Assert.False(overview.ShowCpu);
        Assert.Equal(1, overview.CardColumns);
        Assert.Equal((0, 2), (overview.CardsRow, overview.CardsRowSpan));

        settings.Display.OverviewTiles = ["cpu"];
        session.ApplySettings(settings);
        Assert.True(overview.ShowCpu);
        Assert.Empty(overview.Cards);
        Assert.Equal(2, overview.CpuRowSpan);
    }

    [Fact]
    public void Cards_share_the_page_axis_cursor_and_incident_markers()
    {
        using var session = TestData.Session();
        using var overview = new OverviewViewModel(session, TestData.Inline);

        overview.SetLinearCommand.Execute(null);

        Assert.All(overview.Cards, c => Assert.Same(overview.Axis, c.Axis));
        Assert.All(overview.Cards, c => Assert.Same(overview.Cursor, c.Cursor));
        Assert.All(overview.Cards, c => Assert.Same(overview.Markers, c.Markers));
        Assert.All(overview.Cards, c => Assert.Same(overview.OpenIncidentCommand, c.MarkerCommand));
    }

    [Fact]
    public async Task Samples_from_another_thread_coalesce_into_one_pending_update()
    {
        var queue = new ConcurrentQueue<Action>();
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var overview = new OverviewViewModel(session, queue.Enqueue);
        var updates = overview.UpdateCount;

        await Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                session.Tick();
            }
        }, TestContext.Current.CancellationToken);

        // One update for the values, one for the process list (they are separate coalescers).
        Assert.Equal(2, queue.Count);
        while (queue.TryDequeue(out var action))
        {
            action();
        }

        Assert.Equal(updates + 1, overview.UpdateCount);
        Assert.Equal(TestData.Start + TimeSpan.FromSeconds(50), overview.Now); // the update reads the latest state

        session.Tick();
        Assert.Single(queue);
    }

    [Fact]
    public void Time_axis_toggle_switches_the_shared_axis()
    {
        using var session = TestData.Session();
        using var overview = new OverviewViewModel(session, TestData.Inline);
        Assert.Equal(TimeAxisMode.Logarithmic, overview.Axis.Mode);

        overview.SetLinearCommand.Execute(null);
        Assert.Equal(TimeAxisMode.Linear, overview.Axis.Mode);
        Assert.False(overview.IsLogarithmic);

        overview.SetLogarithmicCommand.Execute(null);
        Assert.Equal(TimeAxisMode.Logarithmic, overview.Axis.Mode);
    }

    [Fact]
    public void Visible_overview_asks_for_processes()
    {
        using var session = TestData.Session();
        using var overview = new OverviewViewModel(session, TestData.Inline);

        overview.SetActive(true);
        Assert.True(session.ProcessesVisible);
        overview.SetActive(false);
        Assert.False(session.ProcessesVisible);
    }

    [Fact]
    public void Process_panel_is_grouped_and_sorted_by_cpu()
    {
        using var session = TestData.Session();
        using var overview = new OverviewViewModel(session, TestData.Inline);

        Assert.Equal("Unity Editor", overview.Processes.Rows[0].Name);
        Assert.Equal("×4", overview.Processes.Rows[0].CountText);
        Assert.Equal("412", overview.Processes.ProcessCountText);
    }

    [Fact]
    public void Disposed_page_stops_listening()
    {
        var queue = new ConcurrentQueue<Action>();
        using var session = TestData.Session();
        var overview = new OverviewViewModel(session, queue.Enqueue);

        overview.Dispose();
        session.Tick();

        Assert.Empty(queue);
    }
}

public sealed class MainViewModelTests
{
    [Fact]
    public void Starts_on_the_overview_with_title_and_status_bar_facts()
    {
        using var session = TestData.Session();
        using var main = new MainViewModel(session, TestData.Inline);

        Assert.IsType<OverviewViewModel>(main.CurrentPage);
        Assert.True(main.Groups[0].Items[0].IsSelected);
        Assert.Equal(["MONITOR", "SYSTEM", "ANALYZE"], main.Groups.Select(g => g.Title));
        Assert.Equal("workstation", main.HostName);
        Assert.Equal("up 3d 4h 12m", main.Uptime);
        Assert.Equal("live · 1 s", main.SamplingState);
        Assert.Equal("sources 1 / 1", main.SourcesText);
        Assert.True(main.SourcesHealthy);
        Assert.Equal("412 processes", main.ProcessCountText);
        Assert.EndsWith(" threads", main.ThreadCountText, StringComparison.Ordinal);
        Assert.Equal("history 24 h", main.HistoryText);
        Assert.Equal("demo data", main.CollectorText);
    }

    [Fact]
    public void Navigation_selects_one_entry_and_keeps_pages()
    {
        using var session = TestData.Session();
        using var main = new MainViewModel(session, TestData.Inline);
        var overview = main.CurrentPage;

        var hardware = main.Groups[1].Items.Single(i => i.Key == "hardware");
        hardware.SelectCommand.Execute(null);

        var page = Assert.IsType<Helm.App.ViewModels.Pages.HardwarePageViewModel>(main.CurrentPage);
        Assert.Equal("Hardware", page.Title);
        Assert.True(hardware.IsSelected);
        Assert.Single(main.Groups.SelectMany(g => g.Items).Append(main.SettingsItem), i => i.IsSelected);
        Assert.False(session.ProcessesVisible);

        main.Navigate("overview");
        Assert.Same(overview, main.CurrentPage);
        Assert.True(session.ProcessesVisible);

        main.SettingsItem.SelectCommand.Execute(null);
        Assert.True(main.SettingsItem.IsSelected);
    }
}
