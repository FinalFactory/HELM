using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Performance;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

public sealed class HardwarePageViewModelTests
{
    [Fact]
    public void The_tree_holds_every_component_and_sensor_by_parent()
    {
        using var session = PerformanceTestData.Session();
        using var page = new HardwarePageViewModel(session, TestData.Inline);
        var catalog = session.Latest.Catalog;

        Assert.Equal(catalog.Sensors.Count, page.AllSensors.Count);
        Assert.Equal(catalog.Components.Count + catalog.Sensors.Count, page.Rows.Count);
        var root = Assert.IsType<ComponentNodeViewModel>(page.Rows[0]);
        Assert.Equal("system", root.Id);
        Assert.Equal("workstation", root.Name);

        // cpu/0 sits below cpu below system; its sensors one level deeper.
        var package = page.Rows.OfType<ComponentNodeViewModel>().Single(n => n.Id == "cpu/0");
        Assert.Equal(2, package.Depth);
        Assert.Equal("CPU PACKAGE", package.KindText);
        var core = page.AllSensors.Single(r => r.Id == "cpu/0/core/3/utilization");
        Assert.Equal(3, core.Depth);
        Assert.Equal("CpuCoreUtilization", core.RoleText);
        Assert.Equal("demo", core.Provider);
        Assert.Equal("low", core.CostText);

        // Platform-specific sensors are in the tree like any other.
        var platform = page.AllSensors.Single(r => r.Id == "system/demo/context-switches");
        Assert.Equal("", platform.RoleText);
        Assert.NotEqual(SensorFormatter.NotAvailable, platform.Value);
        Assert.StartsWith(ValueFormatterCount(catalog.Sensors.Count) + " sensors · ", page.CountText,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Minimum_and_maximum_are_tracked_since_the_page_opened()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = PerformanceTestData.Session(time);
        using var page = new HardwarePageViewModel(session, TestData.Inline);
        page.SetActive(true);
        var cpu = page.AllSensors.Single(r => r.Id == "cpu/utilization");
        var seen = new List<double> { SyntheticSignals.Cpu(0) };
        for (var i = 1; i <= 10; i++)
        {
            PerformanceTestData.Advance(time, session, 1);
            seen.Add(SyntheticSignals.Cpu(-i));
        }

        Assert.Equal(seen.Min(), cpu.Minimum, 9);
        Assert.Equal(seen.Max(), cpu.Maximum, 9);
        Assert.True(cpu.Minimum < cpu.Maximum);
        Assert.Equal(Formatting.ValueFormatter.Default.Format(seen.Max(), SensorUnit.Percent).ToString(),
            cpu.MaximumText);

        // Tracked while hidden too; only the texts wait until the page is shown again.
        page.SetActive(false);
        var shownText = cpu.MaximumText;
        for (var i = 11; i <= 40; i++)
        {
            PerformanceTestData.Advance(time, session, 1);
            seen.Add(SyntheticSignals.Cpu(-i));
        }

        Assert.Equal(seen.Max(), cpu.Maximum, 9);
        Assert.Equal(seen.Min(), cpu.Minimum, 9);
        Assert.Equal(shownText, cpu.MaximumText);
        page.SetActive(true);
        Assert.Equal(Formatting.ValueFormatter.Default.Format(cpu.Maximum, SensorUnit.Percent).ToString(),
            cpu.MaximumText);

        // A sensor that is never available keeps dashes.
        var onDemand = page.AllSensors.Single(r => r.Id == "cpu/0/physical-core/0/power");
        Assert.Equal(SensorFormatter.NotAvailable, onDemand.MinimumText);
        Assert.Equal(SensorFormatter.NotAvailable, onDemand.Value);
    }

    [Fact]
    public void Search_filters_by_name_and_id_and_keeps_the_path()
    {
        using var session = PerformanceTestData.Session();
        using var page = new HardwarePageViewModel(session, TestData.Inline);

        page.SearchText = "temperature";
        var sensors = page.Rows.OfType<SensorRowViewModel>().ToList();
        Assert.NotEmpty(sensors);
        Assert.All(sensors, s => Assert.True(
            s.Name.Contains("temperature", StringComparison.OrdinalIgnoreCase) ||
            s.Id.Contains("temperature", StringComparison.OrdinalIgnoreCase), s.Id));
        Assert.Contains(sensors, s => s.Id == "storage/sda/temperature");
        // The path down to a match stays visible: system → storage → sda.
        var nodes = page.Rows.OfType<ComponentNodeViewModel>().Select(n => n.Id).ToList();
        Assert.Equal(["system", "cpu", "cpu/0", "gpu/pci-0000:01:00.0", "gpu/pci-0000:7c:00.0", "storage",
            "storage/nvme0", "storage/nvme1", "storage/sda", "thermal/acpi-tz00"], nodes);
        Assert.Equal(sensors.Count + " matching sensors", page.CountText);

        // A matching component shows all of its sensors.
        page.SearchText = "GPU/PCI-0000:7C";
        Assert.Equal(session.Latest.Catalog.GetSensors(new ComponentId("gpu/pci-0000:7c:00.0")).Count,
            page.Rows.OfType<SensorRowViewModel>().Count());

        page.SearchText = "no such sensor";
        Assert.Empty(page.Rows);
        Assert.True(page.HasNoMatches);

        page.SearchText = "";
        Assert.False(page.HasNoMatches);
        Assert.Equal(session.Latest.Catalog.Components.Count + session.Latest.Catalog.Sensors.Count, page.Rows.Count);
    }

    [Fact]
    public void Collapsing_and_expanding_a_component_changes_only_its_range()
    {
        using var session = PerformanceTestData.Session();
        using var page = new HardwarePageViewModel(session, TestData.Inline);
        var all = page.Rows.ToList();
        var cpu = page.Rows.OfType<ComponentNodeViewModel>().Single(n => n.Id == "cpu");
        var cpuSensors = session.Latest.Catalog.GetSensors(ComponentIds.Cpu).Count +
            session.Latest.Catalog.GetSensors(ComponentIds.CpuPackage(0)).Count + 1; // + the package node

        cpu.ToggleCommand.Execute(null);
        Assert.False(cpu.IsExpanded);
        Assert.Equal("▸", cpu.Glyph);
        Assert.Equal(all.Count - cpuSensors, page.Rows.Count);
        Assert.Same(all[all.IndexOf(cpu) + cpuSensors + 1], page.Rows[page.Rows.IndexOf(cpu) + 1]);

        cpu.ToggleCommand.Execute(null);
        Assert.Equal(all, page.Rows);
    }

    [Fact]
    public void Switching_an_on_demand_sensor_requests_it_and_disposes_the_token()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var fake = PerformanceTestData.Session(time);
        using var session = new RequestCountingSession(fake);
        using var page = new HardwarePageViewModel(session, TestData.Inline);
        page.SetActive(true);
        var row = page.AllSensors.Single(r => r.Id == "cpu/0/physical-core/2/power");
        Assert.True(row.IsOnDemand);
        Assert.True(row.CanRequest);
        Assert.Equal("on demand", row.CostText);

        row.IsRequested = true;
        Assert.Equal(1, session.RequestCount);
        PerformanceTestData.Advance(time, fake, 1);
        Assert.NotEqual(SensorFormatter.NotAvailable, row.Value);
        Assert.False(double.IsNaN(row.Maximum));

        row.IsRequested = false;
        Assert.Equal(1, session.DisposeCount);
        PerformanceTestData.Advance(time, fake, 1);
        Assert.Equal(SensorFormatter.NotAvailable, row.Value);

        // Hidden pages hold no tokens; the wish survives and is requested again when shown.
        row.IsRequested = true;
        page.SetActive(false);
        Assert.Equal(0, session.ActiveCount);
        page.SetActive(true);
        Assert.Equal(1, session.ActiveCount);
        page.Dispose();
        Assert.Equal(0, session.ActiveCount);
    }

    [Fact]
    public void System_devices_providers_and_diagnostics_are_shown()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = PerformanceTestData.Session(time);
        using var page = new HardwarePageViewModel(session, TestData.Inline);
        page.SetActive(true);
        PerformanceTestData.Advance(time, session, 2);

        Assert.Equal(["Host", "OS", "Version", "Platform", "Booted", "Collector"], page.SystemFacts.Select(f => f.Label));
        Assert.Equal("workstation", page.SystemFacts[0].Value);
        // The demo host booted 3 d 4 h 12 min before the session started: a sortable local date and time.
        Assert.Equal(Formatting.ValueFormatter.FormatDateTime(TestData.Start - new TimeSpan(3, 4, 12, 0)),
            page.SystemFacts[4].Value);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", page.SystemFacts[4].Value);
        Assert.Equal("up 3d 4h 12m", page.Uptime);

        var gpu = page.Devices.Single(d => d.Id == "gpu/pci-0000:01:00.0");
        Assert.Equal("GPU", gpu.Kind);
        Assert.Contains(gpu.Facts, f => f.Label == "Dedicated memory" && f.Value == "24.0 GiB");
        Assert.Contains(gpu.Facts, f => f.Label == "PCI id" && f.Value == "10de:2684");
        var memory = page.Devices.Single(d => d.Id == "memory");
        Assert.Equal(new FactViewModel("Installed", "64.0 GiB"), memory.Facts[0]);
        Assert.Contains(page.Devices, d => d.Kind == "BATTERY");
        var disk = page.Devices.Single(d => d.Id == "storage/sda");
        Assert.Contains(disk.Facts, f => f.Label == "Capacity" && f.Value == "7.3 TiB");

        var provider = Assert.Single(page.Providers);
        Assert.Equal("demo", provider.Name);
        Assert.Equal("active", provider.StateText);
        Assert.True(provider.IsHealthy);
        Assert.Equal(session.Latest.Catalog.Sensors.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            provider.SensorsText);
        Assert.EndsWith(" ms", provider.AverageText, StringComparison.Ordinal);
        Assert.False(provider.HasError);
        Assert.Equal(["Demo mode: all values are synthetic."], page.Diagnostics);
    }

    private static string ValueFormatterCount(int count) => Formatting.ValueFormatter.FormatCount(count);
}

/// <summary>The Hardware page in the real window, with screenshots for review.</summary>
public sealed class HardwarePageViewTests
{
    [AvaloniaFact]
    public void Hardware_tree_expanded()
    {
        using var window = new PerformanceWindow("hardware");
        window.Advance(3);

        var tree = window.Find<ListBox>("SensorTree");
        var page = (HardwarePageViewModel)window.ViewModel.CurrentPage!;
        Assert.Equal(page.Rows.Count, tree.ItemCount);
        // Virtualised: only the visible rows have containers.
        Assert.InRange(tree.GetRealizedContainers().Count(), 1, 40);
        Assert.Equal("up 3d 4h 12m", window.Find<TextBlock>("UptimeText").Text);
        Assert.True(window.BottomRight(tree).X <= 1440 && window.BottomRight(tree).Y <= 900);
        Screenshots.Save(window.Window);

        // The left column scrolled to the provider table.
        var info = window.Find<ScrollViewer>("InfoScroller");
        info.Offset = new Avalonia.Vector(0, info.Extent.Height);
        PerformanceWindow.Pump();
        Screenshots.Save(window.Window, "Hardware_providers");
    }

    [AvaloniaFact]
    public void Hardware_tree_filtered()
    {
        using var window = new PerformanceWindow("hardware");
        window.Click(window.Find<TextBox>("SensorSearchBox"));
        window.Window.KeyTextInput("power");
        PerformanceWindow.Pump();

        var page = (HardwarePageViewModel)window.ViewModel.CurrentPage!;
        Assert.Equal("power", page.SearchText);
        Assert.All(page.Rows.OfType<SensorRowViewModel>(),
            r => Assert.Contains("power", r.Name + r.Id, StringComparison.OrdinalIgnoreCase));

        // Switch one on-demand sensor on through its chip.
        var toggle = window.Window.GetVisualDescendants().OfType<ToggleButton>()
            .First(t => t.IsVisible && t.Classes.Contains("chip"));
        window.Click(toggle);
        Assert.True(toggle.IsChecked);
        window.Advance(1);
        Screenshots.Save(window.Window);
    }
}
