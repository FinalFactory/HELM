using Helm.App.Formatting;
using Helm.App.ViewModels;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.Tests;

public sealed class ProcessTableViewModelTests
{
    private const ProcessFields AllFields = ProcessFields.CpuTime | ProcessFields.WorkingSet |
        ProcessFields.PrivateBytes | ProcessFields.ThreadCount;

    private static ProcessInfo Process(int pid, string name, double cpu, ulong memory, long start = 100,
        string? group = null) =>
        new(pid, 1, start, name, null, null, group ?? name.ToUpperInvariant(), cpu, memory, memory, 4, 0, double.NaN,
            double.NaN);

    private static ProcessSnapshot Snapshot(ProcessFields fields, params ProcessInfo[] processes) =>
        new(TestData.Start, fields, processes);

    private static ProcessTableViewModel Table(params ProcessInfo[] processes)
    {
        var table = new ProcessTableViewModel();
        table.Update(Snapshot(AllFields, processes));
        return table;
    }

    [Fact]
    public void Processes_of_one_application_become_one_row_with_a_count()
    {
        var table = Table(
            Process(5302, "firefox", 2, 100, start: 10),
            Process(5309, "firefox", 1, 50, start: 20),
            Process(5316, "firefox", 0.5, 25, start: 30),
            Process(41822, "git", 1, 10));

        var firefox = table.Rows[0];
        Assert.Equal("firefox", firefox.Name);
        Assert.Equal("×3", firefox.CountText);
        Assert.Equal(5302, firefox.ProcessId); // the one that started first
        Assert.Equal(3.5, firefox.CpuPercent, 9);
        Assert.Equal(175UL, firefox.MemoryBytes);
        Assert.Equal("", table.Rows[1].CountText);
        Assert.Equal("4", table.ProcessCountText);
    }

    [Fact]
    public void Default_sort_is_cpu_descending_and_bars_are_relative_to_the_busiest_row()
    {
        var table = Table(Process(1, "a", 1, 300), Process(2, "b", 4, 100), Process(3, "c", 2, 200));

        Assert.Equal(["b", "c", "a"], table.Rows.Select(r => r.Name));
        Assert.Equal(1, table.Rows[0].CpuFraction);
        Assert.Equal(0.5, table.Rows[1].CpuFraction);
        Assert.Equal(1, table.Rows[2].MemoryFraction);
        Assert.Equal("CPU ↓", table.CpuHeader);
        Assert.True(table.IsCpuSorted);
    }

    [Fact]
    public void Sorting_switches_columns_and_toggles_direction()
    {
        var table = Table(Process(30, "beta", 1, 300), Process(10, "Alpha", 4, 100), Process(20, "gamma", 2, 200));

        table.SortCommand.Execute(ProcessColumn.Name);
        Assert.Equal(["Alpha", "beta", "gamma"], table.Rows.Select(r => r.Name));
        Assert.Equal("NAME ↑", table.NameHeader);
        Assert.Equal("CPU", table.CpuHeader);

        table.SortCommand.Execute(ProcessColumn.Name);
        Assert.Equal(["gamma", "beta", "Alpha"], table.Rows.Select(r => r.Name));

        table.SortCommand.Execute(ProcessColumn.Memory);
        Assert.Equal(["beta", "gamma", "Alpha"], table.Rows.Select(r => r.Name));

        table.SortCommand.Execute(ProcessColumn.Pid);
        Assert.Equal([10, 20, 30], table.Rows.Select(r => r.ProcessId));
    }

    [Fact]
    public void Filter_matches_name_case_insensitively_or_pid_prefix()
    {
        var table = Table(Process(5302, "Firefox", 1, 1), Process(41822, "git", 1, 1), Process(530, "sshd", 1, 1));

        table.FilterText = "fire";
        Assert.Equal(["Firefox"], table.Rows.Select(r => r.Name));

        table.FilterText = "530";
        Assert.Equal(["Firefox", "sshd"], table.Rows.Select(r => r.Name).Order());

        table.FilterText = "nothing";
        Assert.Empty(table.Rows);

        table.FilterText = "";
        Assert.Equal(3, table.Rows.Count);
        Assert.Equal("3", table.ProcessCountText); // the header counts all processes, not the filtered ones
    }

    [Fact]
    public void Unknown_cpu_shows_a_dash_and_sorts_last()
    {
        var table = Table(Process(1, "new", double.NaN, 1), Process(2, "old", 0.1, 1));

        Assert.Equal(["old", "new"], table.Rows.Select(r => r.Name));
        Assert.Equal(SensorFormatter.NotAvailable, table.Rows[1].CpuText);
    }

    [Fact]
    public void Fields_the_platform_does_not_fill_show_a_dash()
    {
        var table = new ProcessTableViewModel();
        table.Update(Snapshot(ProcessFields.CpuTime, Process(1, "a", 1, 0)));

        Assert.Equal(SensorFormatter.NotAvailable, table.Rows[0].MemoryText);
        Assert.NotEqual(SensorFormatter.NotAvailable, table.Rows[0].CpuText);
    }

    [Fact]
    public void Selection_survives_an_update()
    {
        var table = Table(Process(1, "a", 1, 1), Process(2, "b", 2, 1));
        table.SelectedRow = table.Rows.Single(r => r.Name == "a");

        table.Update(Snapshot(AllFields, Process(1, "a", 5, 1), Process(2, "b", 2, 1)));

        Assert.Equal("a", table.SelectedRow?.Name);
        Assert.Same(table.Rows[0], table.SelectedRow);
    }

    [Fact]
    public void Empty_snapshot_shows_a_dash_for_the_count()
    {
        var table = new ProcessTableViewModel();
        table.Update(ProcessSnapshot.Empty);

        Assert.Equal(SensorFormatter.NotAvailable, table.ProcessCountText);
        Assert.Empty(table.Rows);
    }
    [Fact]
    public void An_update_reloads_the_same_row_objects_and_announces_only_what_changed()
    {
        var table = Table(Process(1, "a", 4, 100), Process(2, "b", 2, 100), Process(3, "c", 1, 100));
        var rows = table.Rows.ToList();
        var changed = new List<string?>();
        rows[1].PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // b's CPU changes, nothing moves.
        table.Update(Snapshot(AllFields, Process(1, "a", 4, 100), Process(2, "b", 3, 100), Process(3, "c", 1, 100)));

        Assert.Equal(rows, table.Rows);
        Assert.Equal("b", table.Rows[1].Name);
        Assert.Equal(3, table.Rows[1].CpuPercent, 9);
        Assert.Equal([nameof(ProcessRowViewModel.ChangedColumns)], changed);
        Assert.True(rows[1].HasChanged(ProcessColumn.Cpu)); // value, text and bar
        Assert.False(rows[1].HasChanged(ProcessColumn.Pid));
        Assert.False(rows[1].HasChanged(ProcessColumn.Memory));
        Assert.False(rows[1].HasChanged(ProcessColumn.Threads));

        // c overtakes b: the second row object now shows c, and says so.
        changed.Clear();
        table.Update(Snapshot(AllFields, Process(1, "a", 4, 100), Process(2, "b", 1, 100), Process(3, "c", 3.5, 100)));

        Assert.Equal(rows, table.Rows);
        Assert.Equal(["a", "c", "b"], table.Rows.Select(r => r.Name));
        Assert.Equal("3", table.Rows[1].PidText);
        Assert.Contains(nameof(ProcessRowViewModel.Name), changed);
        Assert.Contains(nameof(ProcessRowViewModel.Key), changed);
        Assert.Contains(nameof(ProcessRowViewModel.ChangedColumns), changed);
        Assert.True(table.Rows[1].HasChanged(ProcessColumn.Pid));
    }

    [Fact]
    public void Rows_are_added_and_removed_at_the_end_and_the_selection_follows_its_process()
    {
        var table = Table(Process(1, "a", 4, 100), Process(2, "b", 2, 100));
        var first = table.Rows[0];
        table.SelectedRow = table.Rows[1]; // b
        var selectionChanges = 0;
        table.SelectionChanged += () => selectionChanges++;

        // A new busier process pushes b down a row.
        table.Update(Snapshot(AllFields, Process(1, "a", 4, 100), Process(2, "b", 2, 100), Process(3, "c", 3, 100)));

        Assert.Equal(3, table.Rows.Count);
        Assert.Same(first, table.Rows[0]);
        Assert.Equal("b", table.SelectedRow?.Name);
        Assert.Same(table.Rows[2], table.SelectedRow);
        Assert.Equal(0, selectionChanges);

        // b exits: the list shrinks and nothing is selected any more.
        table.Update(Snapshot(AllFields, Process(1, "a", 4, 100), Process(3, "c", 3, 100)));

        Assert.Equal(["a", "c"], table.Rows.Select(r => r.Name));
        Assert.Null(table.SelectedRow);
        Assert.Equal(1, selectionChanges);
    }

    [Fact]
    public void Changing_the_formatter_announces_every_text()
    {
        var table = Table(Process(1, "a", 4, 100));
        var changed = new List<string?>();
        table.Rows[0].PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        table.Formatter = ValueFormatter.From(new Helm.Runtime.Settings.DisplaySettings { NetworkUnit = Helm.Runtime.Settings.NetworkUnit.BytesPerSecond });

        Assert.Contains(nameof(ProcessRowViewModel.ChangedColumns), changed);
        Assert.True(table.Rows[0].HasChanged(ProcessColumn.Cpu));
        Assert.True(table.Rows[0].HasChanged(ProcessColumn.Memory));
        Assert.True(table.Rows[0].HasChanged(ProcessColumn.Threads));
        Assert.True(table.Rows[0].HasChanged(ProcessColumn.Network));
    }
}
