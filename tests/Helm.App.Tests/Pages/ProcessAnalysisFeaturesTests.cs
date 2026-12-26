using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.Formatting;
using Helm.App.Tests.Shell;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Processes;
using Helm.App.Views;
using Helm.App.Views.Processes;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

public sealed class ProcessAnalysisFeaturesTests
{
    private const ProcessFields Fields = ProcessFields.CpuTime | ProcessFields.WorkingSet |
        ProcessFields.PrivateBytes | ProcessFields.ThreadCount | ProcessFields.HandleCount |
        ProcessFields.ParentProcessId | ProcessFields.IoBytes | ProcessFields.StartTime;

    private static ProcessInfo Proc(int pid, int parentPid, string name, double cpu, ulong memory,
        int threads = 2, int handles = 10, double ioRead = 0, double ioWrite = 0, string? user = "flo") =>
        new(pid, parentPid, ProcessFixtures.Time.AddMinutes(-5).UtcTicks, name, "/usr/bin/" + name, user,
            "/usr/bin/" + name, cpu, memory, memory, threads, handles, ioRead, ioWrite);

    private static ProcessSnapshot TreeSnapshot() => new(ProcessFixtures.Time, Fields,
    [
        // Root A: quiet parent (1% CPU, 10 MiB) with two heavy children -> subtree 26% CPU, 610 MiB (3 processes)
        Proc(10, 0, "supervisor", 1.0, 10 * 1024 * 1024, threads: 2, handles: 20, ioRead: 100, user: "root"),
        Proc(11, 10, "worker-a", 15.0, 400 * 1024 * 1024, threads: 8, handles: 50, ioRead: 400, user: "flo"),
        Proc(12, 10, "worker-b", 10.0, 200 * 1024 * 1024, threads: 4, handles: 30, ioRead: 500, user: "flo"),
        // Root B: busy solo process (20% CPU, 100 MiB) -> beats Root A when not summed, loses to Root A when summed
        Proc(20, 0, "solo-heavy", 20.0, 100 * 1024 * 1024, threads: 6, handles: 40, ioRead: 200, user: "flo"),
    ]);

    [Fact]
    public void Tree_subtree_sum_is_off_by_default_and_rolls_up_additive_columns_when_enabled()
    {
        var table = new ProcessTableViewModel
        {
            AllowExpand = true,
            Mode = ProcessListMode.Tree,
            Layout = new ProcessColumnLayout([
                ProcessColumn.Name, ProcessColumn.Pid, ProcessColumn.Cpu, ProcessColumn.Memory,
                ProcessColumn.Threads, ProcessColumn.Handles, ProcessColumn.User,
            ]),
        };
        table.Update(TreeSnapshot());

        // Default: self values only, solo-heavy (20%) sorts before supervisor (1%).
        Assert.False(table.SumSubtrees);
        Assert.Equal("solo-heavy", table.Rows[0].Name);
        var supervisorSelf = table.Rows.Single(r => r.Name == "supervisor");
        Assert.Equal(1.0, supervisorSelf.CpuPercent, 6);
        Assert.Equal("", supervisorSelf.CountText);
        Assert.False(supervisorSelf.IsSubtreeSum);

        // Enable subtree sum: supervisor rolls up its children (1 + 15 + 10 = 26%) and bubbles above solo-heavy!
        table.SumSubtrees = true;
        Assert.Equal("supervisor", table.Rows[0].Name);
        var supervisorSum = table.Rows[0];
        Assert.True(supervisorSum.IsSubtreeSum);
        Assert.Equal(3, supervisorSum.Count);
        Assert.Equal("×3", supervisorSum.CountText);
        Assert.Equal(26.0, supervisorSum.CpuPercent, 6);
        Assert.Equal(610UL * 1024 * 1024, supervisorSum.MemoryBytes);
        Assert.Equal("14", supervisorSum.ThreadsText);
        Assert.Equal("100", supervisorSum.HandlesText);

        // Identity columns stay the node's own values (not blanked like application groups).
        Assert.Equal("10", supervisorSum.PidText);
        Assert.Equal("root", supervisorSum.UserText);

        // Tooltip explains both subtree total and self value.
        var cpuTip = supervisorSum.CellToolTip(ProcessColumn.Cpu);
        Assert.NotNull(cpuTip);
        Assert.Contains("Subtree total (3 processes)", cpuTip, StringComparison.Ordinal);
        Assert.Contains("26.0 %", cpuTip, StringComparison.Ordinal);
        Assert.Contains("Self: 1.0 %", cpuTip, StringComparison.Ordinal);

        // Collapsing supervisor keeps its full subtree total unchanged.
        table.ToggleExpandCommand.Execute(supervisorSum);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(26.0, table.Rows[0].CpuPercent, 6);
        Assert.Equal("×3", table.Rows[0].CountText);
    }

    [Fact]
    public void Tree_subtree_sum_ignores_nan_descendants_when_other_nodes_have_finite_values()
    {
        var snapshot = new ProcessSnapshot(ProcessFixtures.Time, Fields,
        [
            Proc(10, 0, "parent", 4.0, 100),
            Proc(11, 10, "fresh-child", double.NaN, 50),
            Proc(12, 10, "busy-child", 6.0, 200),
            Proc(20, 0, "all-nan-parent", double.NaN, 10),
            Proc(21, 20, "all-nan-child", double.NaN, 20),
        ]);
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Tree, SumSubtrees = true };
        table.Update(snapshot);

        var parent = table.Rows.Single(r => r.Name == "parent");
        Assert.Equal(10.0, parent.CpuPercent, 6);
        Assert.Equal(350UL, parent.MemoryBytes);

        // Honest data: when every node in the subtree is NaN, the subtree sum stays NaN.
        var allNan = table.Rows.Single(r => r.Name == "all-nan-parent");
        Assert.True(double.IsNaN(allNan.CpuPercent));
        Assert.Equal(SensorFormatter.NotAvailable, allNan.CpuText);
    }

    [Fact]
    public void Tree_subtree_sum_handles_parent_cycles_safely()
    {
        var snapshot = new ProcessSnapshot(ProcessFixtures.Time, Fields,
        [
            Proc(100, 101, "cycle-a", 3.0, 100),
            Proc(101, 100, "cycle-b", 5.0, 200),
        ]);
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Tree, SumSubtrees = true };
        table.Update(snapshot);

        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(8.0, table.Rows[0].CpuPercent, 6);
    }

    [Fact]
    public void Milestones_mark_percent_thresholds_descending_and_ascending()
    {
        var snapshot = new ProcessSnapshot(ProcessFixtures.Time, Fields,
        [
            Proc(1, 0, "maxed", 100.0, 100),
            Proc(2, 0, "very-high", 82.0, 100),
            Proc(3, 0, "high", 60.0, 100),
            Proc(4, 0, "mid", 35.0, 100),
            Proc(5, 0, "quarter", 18.0, 100),
            Proc(6, 0, "ten", 9.9, 100),
            Proc(7, 0, "five-a", 4.2, 100),
            Proc(8, 0, "five-b", 2.1, 100),
            Proc(9, 0, "one", 0.8, 100),
            Proc(10, 0, "idle", 0.0, 100),
            Proc(11, 0, "unknown", double.NaN, 100),
        ]);
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Flat, ShowMilestones = true };
        table.Update(snapshot);

        Assert.True(table.ShowMilestoneRail);
        // 100% and 82% share the top 75%-100% band without duplicating the 100% marker; 4.2% and 2.1% share 5%.
        Assert.Equal(
            ["100%", null, "75%", "50%", "25%", "10%", "5%", null, "1%", "0.1%", SensorFormatter.NotAvailable],
            table.Rows.Select(r => r.Milestone.Label));
        Assert.True(table.Rows[0].Milestone.IsTop);
        Assert.False(table.Rows[2].Milestone.IsTop);
        Assert.Equal("CPU: 1% – 5%", table.Rows[6].MilestoneToolTip());

        // Toggle sort to ascending: unknown first, then <0.1%, 0.5%, 1%, 5%, 10%, 25%, 50%, 75%.
        table.Sort(ProcessColumn.Cpu);
        Assert.False(table.SortDescending);
        Assert.Equal(
            [SensorFormatter.NotAvailable, "<0.1%", "0.5%", "1%", null, "5%", "10%", "25%", "50%", "75%", null],
            table.Rows.Select(r => r.Milestone.Label));
    }

    [Fact]
    public void Milestones_adapt_to_memory_and_hide_for_text_or_tree_mode()
    {
        const ulong MiB = 1024 * 1024;
        const ulong GiB = 1024 * MiB;
        var snapshot = new ProcessSnapshot(ProcessFixtures.Time, Fields,
        [
            Proc(1, 0, "huge", 1, 9 * GiB),
            Proc(2, 0, "big", 1, 3 * GiB),
            Proc(3, 0, "med", 1, 600 * MiB),
            Proc(4, 0, "small", 1, 100 * MiB),
        ]);
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Flat, ShowMilestones = true };
        table.Update(snapshot);
        table.Sort(ProcessColumn.Memory);

        Assert.True(table.ShowMilestoneRail);
        Assert.Equal(["16 GiB", "4 GiB", "1 GiB", "256 MiB"], table.Rows.Select(r => r.Milestone.Label));

        // Text and ID columns hide the milestone rail.
        table.Sort(ProcessColumn.Name);
        Assert.False(table.ShowMilestoneRail);
        Assert.All(table.Rows, r => Assert.Null(r.Milestone.Label));

        table.Sort(ProcessColumn.Pid);
        Assert.False(table.ShowMilestoneRail);

        // Tree mode hides the milestone rail even when sorted by CPU.
        table.Sort(ProcessColumn.Cpu);
        Assert.True(table.ShowMilestoneRail);
        table.Mode = ProcessListMode.Tree;
        Assert.False(table.ShowMilestoneRail);
        Assert.All(table.Rows, r => Assert.Null(r.Milestone.Label));
    }

    [Fact]
    public void Milestones_skip_expanded_group_members_and_respect_network_unit()
    {
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Grouped, AllowExpand = true, ShowMilestones = true };
        table.Update(ProcessFixtures.Snapshot());

        var firefox = table.Rows.Single(r => r.Name == "firefox");
        table.ToggleExpandCommand.Execute(firefox);
        var children = table.Rows.Where(r => r.Depth > 0).ToList();
        Assert.NotEmpty(children);
        Assert.All(children, c => Assert.Null(c.Milestone.Label));

        // Network unit changes the milestone labels (bit/s vs B/s).
        var bitsLabel = ProcessMilestones.MarkerFor(ProcessColumn.Network, NetworkUnit.BitsPerSecond, true,
            ProcessMilestones.BandOf(ProcessColumn.Network, 500_000, NetworkUnit.BitsPerSecond), int.MinValue).Label;
        var bytesLabel = ProcessMilestones.MarkerFor(ProcessColumn.Network, NetworkUnit.BytesPerSecond, true,
            ProcessMilestones.BandOf(ProcessColumn.Network, 500_000, NetworkUnit.BytesPerSecond), int.MinValue).Label;
        Assert.Equal("10 Mb/s", bitsLabel);
        Assert.Equal("1 M/s", bytesLabel);
    }

    [AvaloniaFact]
    public void Processes_tree_subtree_sum_toggle_and_milestone_ruler_render_cleanly()
    {
        var session = new PageFakeSession();
        session.Publish(ProcessesDemoList.Create(ProcessFixtures.Time));
        using var window = new PageWindow(session, "processes");
        var page = window.Page<ProcessesPageViewModel>();

        // Grouped mode: Milestones toggle is shown and checked, Sum subtree toggle is hidden.
        var milestonesToggle = window.Find<ToggleButton>("MilestonesToggle");
        var subtreeToggle = window.Find<ToggleButton>("SumSubtreesToggle");
        Assert.True(milestonesToggle.IsEffectivelyVisible);
        Assert.True(milestonesToggle.IsChecked);
        Assert.False(subtreeToggle.IsEffectivelyVisible);
        Assert.True(window.Find<Border>("MilestoneHeaderSpacer").IsVisible);
        Assert.Contains(page.Table.Rows, r => r.Milestone.HasLabel);
        Screenshots.Save(window.Window, "Processes_milestones_cpu");

        // Sort by Memory: milestone markers switch to memory sizes.
        window.Click(window.Find<Button>("MemoryHeader"));
        Assert.Contains(page.Table.Rows, r => r.Milestone.Label is not null && r.Milestone.Label.Contains("GiB", StringComparison.Ordinal));
        Screenshots.Save(window.Window, "Processes_milestones_memory");

        // Toggle Milestones off: rail hides cleanly.
        window.Click(milestonesToggle);
        Assert.False(page.Table.ShowMilestones);
        Assert.False(window.Find<Border>("MilestoneHeaderSpacer").IsVisible);

        // Switch to Tree mode with ProcessFixtures (real parent-child hierarchy).
        session.Publish(ProcessFixtures.Snapshot());
        PageWindow.Pump();
        window.Click(window.Find<Button>("TreeButton"));
        Assert.False(milestonesToggle.IsEffectivelyVisible);
        Assert.True(subtreeToggle.IsEffectivelyVisible);
        Assert.False(subtreeToggle.IsChecked);

        // Toggle Sum subtree on: systemd rolls up its whole tree!
        window.Click(subtreeToggle);
        Assert.True(page.Table.SumSubtrees);
        var systemd = page.Table.Rows.Single(r => r.Name == "systemd");
        Assert.True(systemd.IsSubtreeSum);
        Assert.True(systemd.Count > 1);
        Screenshots.Save(window.Window, "Processes_tree_sum_subtree");
    }

    [AvaloniaFact]
    public void Overview_process_selection_shows_jump_bar_and_opens_process_in_Processes()
    {
        using var fixture = new ShellFixture();
        fixture.Advance(2);

        var openBar = fixture.Find<Border>("OpenProcessBar");
        Assert.False(openBar.IsVisible);

        // Single-click the first process row in Overview: selects it and shows the jump bar without leaving Overview.
        var list = fixture.Find<ListBox>("RowList");
        var firstItem = list.GetRealizedContainers().OfType<ListBoxItem>().First();
        var row = Assert.IsType<ProcessRowViewModel>(firstItem.DataContext);
        var expectedPid = row.ProcessId;

        fixture.Click(firstItem);

        Assert.Equal("overview", fixture.ViewModel.CurrentPage?.Key);
        Assert.True(openBar.IsVisible);
        Assert.Contains(row.Name, fixture.Find<TextBlock>("SelectedProcessText").Text, StringComparison.Ordinal);
        fixture.Save("Overview_process_selected");

        // Click "Open in Processes": jumps to Processes with that process selected and details open.
        fixture.Click(fixture.Find<Button>("OpenInProcessesButton"));

        var processes = Assert.IsType<ProcessesPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.True(processes.IsDetailsOpen);
        Assert.Equal(expectedPid, processes.Table.SelectedRow?.ProcessId);
    }

    [AvaloniaFact]
    public void Overview_process_enter_and_double_click_jump_to_Processes()
    {
        using var fixture = new ShellFixture();
        fixture.Advance(2);

        // Select a row and press Enter -> jumps to Processes.
        var overview = Assert.IsType<OverviewViewModel>(fixture.ViewModel.CurrentPage);
        var target = overview.Processes.Rows[1];
        var targetPid = target.ProcessId;
        var list = fixture.Find<ListBox>("RowList");
        var item = list.GetRealizedContainers().OfType<ListBoxItem>()
            .First(c => ReferenceEquals(c.DataContext, target));
        fixture.Click(item);
        fixture.Key(Key.Enter);

        var processes = Assert.IsType<ProcessesPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.True(processes.IsDetailsOpen);
        Assert.Equal(targetPid, processes.Table.SelectedRow?.ProcessId);

        // Navigate back to Overview and double-click a different row -> jumps to Processes.
        fixture.ViewModel.Navigate("overview");
        ShellFixture.Pump();
        var secondTarget = overview.Processes.Rows[2];
        var secondPid = secondTarget.ProcessId;
        var listAgain = fixture.Find<ListBox>("RowList");
        var secondItem = listAgain.GetRealizedContainers().OfType<ListBoxItem>()
            .First(c => ReferenceEquals(c.DataContext, secondTarget));
        var center = secondItem.TranslatePoint(new Point(secondItem.Bounds.Width / 2, secondItem.Bounds.Height / 2),
            fixture.Window)!.Value;
        fixture.Window.MouseMove(center);
        fixture.Window.MouseDown(center, MouseButton.Left);
        fixture.Window.MouseUp(center, MouseButton.Left);
        fixture.Window.MouseDown(center, MouseButton.Left);
        fixture.Window.MouseUp(center, MouseButton.Left);
        ShellFixture.Pump();

        Assert.IsType<ProcessesPageViewModel>(fixture.ViewModel.CurrentPage);
        Assert.Equal(secondPid, processes.Table.SelectedRow?.ProcessId);
    }
}
