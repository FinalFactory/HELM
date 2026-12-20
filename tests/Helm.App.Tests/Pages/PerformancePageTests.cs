using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Performance;
using Helm.App.Views.Performance;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

public sealed class PerformancePageViewModelTests
{
    private const string Gpu = "gpu/pci-0000:01:00.0";
    private const string IntegratedGpu = "gpu/pci-0000:7c:00.0";

    [Fact]
    public void Device_list_is_built_from_the_catalog()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);

        Assert.Equal(
            ["CPU", "MEMORY", "GPU 0", "GPU 1", "DISK 0", "DISK 1", "DISK 2", "NETWORK 0", "NETWORK 1"],
            page.Devices.Select(d => d.Label));
        Assert.Equal(["cpu", "memory", Gpu, IntegratedGpu, "storage/nvme0", "storage/nvme1", "storage/sda",
            "net/ethernet", "net/wi-fi"], page.Devices.Select(d => d.Component.Value));
        Assert.Equal("NVIDIA GeForce RTX 4090", page.Devices[2].Name);
        Assert.Same(page.Devices[0], page.SelectedDevice);
        Assert.True(page.Devices[0].IsSelected);
        Assert.False(page.IsEmpty);

        // Headlines through the formatter, sparklines on the headline sensors.
        var cpu = ValueFormatter.Default.Format(SyntheticSignals.Cpu(0), SensorUnit.Percent);
        Assert.Equal(cpu.Number, page.Devices[0].Value);
        Assert.Equal("%", page.Devices[0].Unit);
        Assert.Equal("cpu/utilization", page.Devices[0].SparkSensor?.Value);
        Assert.EndsWith(" of 64.0 GiB", page.Devices[1].Sub, StringComparison.Ordinal);
        Assert.EndsWith("/ 24.0 GiB VRAM", page.Devices[2].Sub, StringComparison.Ordinal);
        Assert.StartsWith("read ", page.Devices[4].Sub, StringComparison.Ordinal);
        Assert.Equal("storage/nvme0/write", page.Devices[4].SparkSecondarySensor?.Value);
        Assert.StartsWith("↑ ", page.Devices[7].Sub, StringComparison.Ordinal);
        Assert.Equal(MetricPalette.DefaultGpu, page.Devices[3].Color);
    }

    [Fact]
    public void Cpu_detail_has_utilization_heat_strip_cores_breakdown_and_package_sensors()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        var detail = page.Detail!;

        Assert.Equal(DeviceKind.Cpu, detail.Kind);
        Assert.Equal("CPU · UTILIZATION", detail.Title);
        Assert.Equal("16 cores · 32 threads", detail.Description);
        Assert.Equal("cpu/utilization", detail.Main.GraphSensor?.Value);
        Assert.Equal(100, detail.Main.Maximum);
        Assert.Equal(32, detail.Cores.Count);
        Assert.Equal(32, detail.CoreLoads.Count);
        Assert.Equal("Core 0", detail.Cores[0].Label);
        Assert.Equal(ValueFormatter.Default.Format(SyntheticSignals.CoreClock(0, 0), SensorUnit.Hertz).ToString(),
            detail.Cores[0].ClockText);
        Assert.Equal(SyntheticSignals.CoreLoad(0, 5), detail.CoreLoads[5], 6);

        Assert.Equal(["CLOCK", "PACKAGE TEMPERATURE", "PACKAGE POWER", "PRESSURE (SOME)"],
            detail.Graphs.Select(g => g.Title));
        var power = detail.Graphs[2];
        Assert.Equal(ValueFormatter.Default.Format(SyntheticSignals.CpuPackagePower(0), SensorUnit.Watt).Number,
            power.Value);
        Assert.Equal("W", power.Unit);

        var breakdown = Assert.Single(detail.BarGroups);
        Assert.Equal("BREAKDOWN", breakdown.Title);
        Assert.Equal(["User", "System", "Interrupts", "Deferred interrupts"], breakdown.Rows.Select(r => r.Label));
        Assert.InRange(breakdown.Rows[0].Fraction, 0.001, 1);

        Assert.Contains(detail.Facts, f => f.Label == "Model" && f.Value.Contains("9950X3D", StringComparison.Ordinal));
    }

    [Fact]
    public void Sensors_no_section_shows_are_listed_under_more_sensors()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);

        // CPU: EMI-like energy and per-core power (on demand) have no dedicated section.
        var more = page.Detail!.MoreSensors.Select(r => r.Id).ToList();
        Assert.Contains("cpu/0/energy", more);
        Assert.Contains("cpu/0/physical-core/0/power", more);
        Assert.DoesNotContain("cpu/utilization", more);
        Assert.DoesNotContain("cpu/0/core/3/clock", more);

        // Disk: operation rates are platform data without a role.
        page.Select(new ComponentId("storage/nvme0"));
        Assert.Equal(["Read operations", "Write operations"], page.Detail!.MoreSensors.Select(r => r.Name));
        Assert.NotEqual(SensorFormatter.NotAvailable, page.Detail.MoreSensors[0].Value);

        // Network interface: packet rates.
        page.Select(new ComponentId("net/wi-fi"));
        Assert.Equal(["Packets received", "Packets sent"], page.Detail!.MoreSensors.Select(r => r.Name));
        Assert.Contains(page.Detail.Figures, f => f.Label == "Link speed");
    }

    [Fact]
    public void Gpu_detail_merges_vendor_and_d3d_sensors_on_one_component()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        page.Select(new ComponentId(Gpu));
        var detail = page.Detail!;

        Assert.Equal(Gpu + "/utilization", detail.Main.GraphSensor?.Value);
        Assert.Equal(["MEMORY USED", "TEMPERATURE", "POWER", "CORE CLOCK", "FAN"], detail.Graphs.Select(g => g.Title));
        Assert.Equal(SyntheticSignals.GpuMemoryTotalBytes, detail.Graphs[0].Maximum);
        Assert.Equal("RPM", detail.Graphs[4].Unit); // measured fan speed is preferred over the duty target

        var engines = Assert.Single(detail.BarGroups);
        Assert.Equal("ENGINES", engines.Title);
        Assert.Equal(["Memory controller", "Video encode", "Video decode", "D3D utilization", "D3D 3D engine",
            "D3D copy engine", "D3D video decode", "D3D video encode", "D3D compute"], engines.Rows.Select(r => r.Label));

        Assert.Contains(detail.Figures, f => f.Label == "Memory" && f.Value.EndsWith("/ 24.0 GiB", StringComparison.Ordinal));
        Assert.Contains(detail.Figures, f => f.Label == "Memory clock");
        Assert.Contains(detail.Figures, f => f.Label == "Fan target duty");
        Assert.Contains(detail.Facts, f => f.Label == "Power limit" && f.Value == "450.0 W");
        Assert.Contains(detail.Facts, f => f.Label == "PCI id" && f.Value == "10de:2684");
        Assert.Equal(["D3D dedicated memory used", "D3D shared memory used", "Energy since driver load"],
            detail.MoreSensors.Select(r => r.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_gpu_with_only_d3d_counters_uses_them()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        page.Select(new ComponentId(IntegratedGpu));
        var detail = page.Detail!;

        Assert.Equal(IntegratedGpu + "/d3d/utilization", detail.Main.GraphSensor?.Value);
        Assert.Equal(512 * 1024 * 1024, detail.Graphs.Single(g => g.Title == "MEMORY USED").Maximum);
        Assert.Contains(detail.MoreSensors, r => r.Name == "D3D shared memory used");
    }

    [Fact]
    public void Memory_detail_graphs_used_available_cached_swap_commit_and_pressure()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        page.Select(ComponentIds.Memory);
        var detail = page.Detail!;

        Assert.Equal("memory/used", detail.Main.GraphSensor?.Value);
        Assert.Equal(SyntheticSignals.MemoryTotalBytes, detail.Main.Maximum);
        Assert.Equal(["AVAILABLE", "CACHED", "SWAP USED", "COMMITTED", "PRESSURE (SOME)", "PRESSURE (FULL)"],
            detail.Graphs.Select(g => g.Title));
        Assert.Equal(16.0 * 1024 * 1024 * 1024, detail.Graphs[2].Maximum);
        Assert.Equal(["Installed", "Load", "Swap", "Commit"], detail.Figures.Select(f => f.Label));
        Assert.EndsWith("/ 16.0 GiB", detail.Figures[2].Value, StringComparison.Ordinal);
        Assert.Empty(detail.MoreSensors);
    }

    [Fact]
    public void Missing_sensors_show_dashes_and_empty_graphs()
    {
        using var session = PerformanceTestData.Session(missing: new HashSet<SensorRole>
        {
            SensorRole.CpuTotalUtilization, SensorRole.CpuPackageTemperature, SensorRole.MemoryTotal,
        });
        using var page = new PerformancePageViewModel(session, TestData.Inline);

        Assert.Equal(SensorFormatter.NotAvailable, page.Devices[0].Value);
        Assert.EndsWith("· —", page.Devices[0].Sub, StringComparison.Ordinal);
        Assert.Null(page.Detail!.Main.GraphSensor);
        Assert.Equal(SensorFormatter.NotAvailable, page.Detail.Main.Value);
        Assert.DoesNotContain(page.Detail.Graphs, g => g.Title == "PACKAGE TEMPERATURE");

        page.Select(ComponentIds.Memory);
        Assert.Equal(SensorFormatter.NotAvailable, page.Devices[1].Sub);
        Assert.True(double.IsNaN(page.Detail!.Main.Maximum)); // no installed memory: scale to the data
    }

    [Fact]
    public void Selecting_a_device_requests_its_on_demand_sensors_and_releases_them()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var fake = PerformanceTestData.Session(time);
        using var session = new RequestCountingSession(fake);
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        var corePower = PerformanceTestData.Sensor(fake, "cpu/0/physical-core/3/power");

        // Not visible yet: the wish list is known, but nothing is requested.
        Assert.Equal(16, page.Requests.Wanted.Count);
        Assert.Equal(0, session.RequestCount);

        page.SetActive(true);
        Assert.Equal(16, session.ActiveCount);
        PerformanceTestData.Advance(time, fake, 1);
        Assert.True(fake.Latest[corePower].IsAvailable);
        var row = page.Detail!.MoreSensors.Single(r => r.Sensor.Id == corePower.Id);
        Assert.NotEqual(SensorFormatter.NotAvailable, row.Value);

        // Another device: the CPU's tokens are disposed, the GPU's energy counter is requested.
        page.Select(new ComponentId(Gpu));
        Assert.Equal(16, session.DisposeCount);
        Assert.Equal([new SensorId(Gpu + "/energy")], session.Active.Keys);
        PerformanceTestData.Advance(time, fake, 1);
        Assert.False(fake.Latest[corePower].IsAvailable);

        // Hidden: every token is released; visible again: requested again.
        page.SetActive(false);
        Assert.Equal(0, session.ActiveCount);
        page.SetActive(true);
        Assert.Equal(1, session.ActiveCount);

        page.Dispose();
        Assert.Equal(0, session.ActiveCount);
    }

    [Fact]
    public void A_hidden_page_skips_samples_and_catches_up_when_shown()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = PerformanceTestData.Session(time);
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        page.SetActive(true);
        var before = page.UpdateCount;
        PerformanceTestData.Advance(time, session, 2);
        Assert.Equal(before + 2, page.UpdateCount);
        Assert.Equal(TestData.Start + TimeSpan.FromSeconds(2), page.Context.Now);

        page.SetActive(false);
        var hidden = page.UpdateCount;
        PerformanceTestData.Advance(time, session, 3);
        Assert.Equal(hidden, page.UpdateCount);

        page.SetActive(true);
        Assert.Equal(hidden + 1, page.UpdateCount);
        Assert.Equal(TestData.Start + TimeSpan.FromSeconds(5), page.Context.Now);
    }

    [Fact]
    public void Samples_are_coalesced_into_one_update()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = PerformanceTestData.Session(time);
        var queue = new List<Action>();
        using var page = new PerformancePageViewModel(session, queue.Add);
        page.SetActive(true);
        var before = page.UpdateCount;

        PerformanceTestData.Advance(time, session, 3);
        Assert.Single(queue);
        queue[0]();
        Assert.Equal(before + 1, page.UpdateCount);
        Assert.Equal(TestData.Start + TimeSpan.FromSeconds(3), page.Context.Now);
    }

    [Fact]
    public void The_time_axis_toggle_switches_every_graph_of_the_page()
    {
        using var session = PerformanceTestData.Session();
        using var page = new PerformancePageViewModel(session, TestData.Inline);
        var context = page.Detail!.Context;
        Assert.Same(context, page.Detail.Graphs[0].Context);
        Assert.Equal(TimeAxisMode.Logarithmic, context.Axis.Mode);

        context.SetLinearCommand.Execute(null);
        Assert.Equal(TimeAxisMode.Linear, page.Context.Axis.Mode);
    }
}

/// <summary>The Performance page in the real window, with screenshots for review.</summary>
public sealed class PerformancePageViewTests
{
    [AvaloniaFact]
    public void Performance_cpu_selected()
    {
        using var window = new PerformanceWindow("performance");
        window.Advance(2);

        var list = window.Find<ListBox>("DeviceList");
        Assert.Equal(9, list.ItemCount);
        var graph = window.Find<TimeGraph>("MainGraph");
        Assert.Equal("cpu/utilization", graph.Sensor?.Value);
        Assert.True(graph.Bounds.Width > 700, $"main graph is {graph.Bounds.Width} px wide");
        Assert.True(graph.Columns.Count > 600);
        Assert.Equal(32, window.Find<CoreHeatStrip>("HeatStrip").Values?.Count);
        var scroller = window.Find<ScrollViewer>("DetailScroller");
        Assert.True(window.BottomRight(scroller).X <= 1440);
        Screenshots.Save(window.Window);

        // The lower part: cores and more sensors.
        scroller.Offset = new Avalonia.Vector(0, scroller.Extent.Height);
        PerformanceWindow.Pump();
        Assert.True(window.Find<ItemsControl>("CoreList").ItemCount == 32);
        Screenshots.Save(window.Window, "Performance_cpu_scrolled");
    }

    [AvaloniaFact]
    public void Performance_gpu_selected()
    {
        using var window = new PerformanceWindow("performance");
        window.Click(DeviceItem(window, 2));
        window.Advance(1);

        var page = (PerformancePageViewModel)window.ViewModel.CurrentPage!;
        Assert.Equal("GPU 0", page.SelectedDevice?.Label);
        Assert.Equal("gpu/pci-0000:01:00.0/utilization", window.Find<TimeGraph>("MainGraph").Sensor?.Value);
        Assert.Equal(5, window.Find<ItemsControl>("GraphList").ItemCount);
        Assert.False(window.Find<Border>("CoresPanel").IsVisible);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Performance_memory_selected()
    {
        using var window = new PerformanceWindow("performance");
        window.Click(DeviceItem(window, 1));
        window.Advance(1);

        Assert.Equal("memory/used", window.Find<TimeGraph>("MainGraph").Sensor?.Value);
        Assert.Equal(6, window.Find<ItemsControl>("GraphList").ItemCount);
        Assert.False(window.Find<Border>("MoreSensorsPanel").IsVisible);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Performance_disk_selected()
    {
        using var window = new PerformanceWindow("performance");
        window.Click(DeviceItem(window, 4));
        window.Advance(1);

        Assert.Equal("storage/nvme0/active", window.Find<TimeGraph>("MainGraph").Sensor?.Value);
        var graphs = window.Window.GetVisualDescendants().OfType<GraphPanel>().ToList();
        Assert.Equal(3, graphs.Count);
        Assert.All(graphs, g => Assert.True(g.Bounds.Width > 200));
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Performance_network_selected()
    {
        using var window = new PerformanceWindow("performance");
        window.Click(DeviceItem(window, 7));
        window.Advance(1);

        Assert.Equal("net/ethernet/receive", window.Find<TimeGraph>("MainGraph").Sensor?.Value);
        Screenshots.Save(window.Window);
    }

    private static Control DeviceItem(PerformanceWindow window, int index)
    {
        var list = window.Find<ListBox>("DeviceList");
        list.ScrollIntoView(index);
        PerformanceWindow.Pump();
        return list.ContainerFromIndex(index) ?? throw new InvalidOperationException("No container " + index);
    }
}

/// <summary>
/// Per-sample cost of the three pages in the real window (view-model update, layout and headless Skia render), with
/// the numbers in the test output. Bounds are loose (CI machines are slow).
/// </summary>
public sealed class PerformancePageCostTests
{
    [AvaloniaTheory]
    [InlineData("performance")]
    [InlineData("hardware")]
    [InlineData("power")]
    public void One_sample_updates_and_renders_the_page_quickly(string page)
    {
        using var window = new PerformanceWindow(page);
        window.Advance(2);
        var watch = new System.Diagnostics.Stopwatch();
        const int Runs = 20;
        long allocated = 0;
        for (var i = 0; i < Runs; i++)
        {
            window.Time.Advance(TimeSpan.FromSeconds(1));
            window.Session.Tick();
            var before = GC.GetAllocatedBytesForCurrentThread();
            watch.Start();
            PerformanceWindow.Pump();
            watch.Stop();
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var perSample = watch.Elapsed.TotalMilliseconds / Runs;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{page}: update + layout + render per sample {perSample:F2} ms, {allocated / Runs / 1024.0:F0} KiB allocated " +
            "on the UI thread per sample");
        Assert.True(perSample < 250, $"one sample took {perSample:F2} ms");
    }
}
