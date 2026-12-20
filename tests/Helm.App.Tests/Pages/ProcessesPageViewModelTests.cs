using System.Collections.Concurrent;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Processes;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

public sealed class ProcessesPageViewModelTests
{
    private static (PageFakeSession Session, ProcessesPageViewModel Page) Create(PageFakeOptions? options = null,
        ProcessSnapshot? snapshot = null)
    {
        var session = new PageFakeSession(options);
        session.Publish(snapshot ?? ProcessFixtures.Snapshot());
        var page = new ProcessesPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        return (session, page);
    }

    /// <summary>Every column shown (the table computes only shown and sorted columns).</summary>
    private static PageFakeOptions EveryColumn() => new()
    {
        Settings = Settings(d => d.ProcessColumns = [.. ProcessColumns.All.Select(ProcessColumns.Key)]),
    };

    private static HelmSettings Settings(Action<DisplaySettings> change)
    {
        var settings = new HelmSettings();
        change(settings.Display);
        return settings;
    }

    [Fact]
    public void Visible_page_asks_for_processes_and_releases_them_when_hidden()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.True(session.ProcessesVisible);
            page.SetActive(false);
            Assert.False(session.ProcessesVisible);
        }
    }

    [Fact]
    public void Hidden_page_does_no_work_until_shown()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.SetActive(false);
            var updates = page.UpdateCount;

            session.Publish(ProcessFixtures.Without(1620));
            session.Publish(ProcessFixtures.Without(1610));
            Assert.Equal(updates, page.UpdateCount);

            page.SetActive(true);
            Assert.Equal(updates + 1, page.UpdateCount);
            Assert.DoesNotContain(page.Table.Rows, r => r.Name == "bash");
        }
    }

    [Fact]
    public void Updates_are_coalesced_into_one_rebuild()
    {
        var queue = new ConcurrentQueue<Action>();
        using var session = new PageFakeSession();
        session.Publish(ProcessFixtures.Snapshot());
        using var page = new ProcessesPageViewModel(session, queue.Enqueue);
        page.SetActive(true);
        var updates = page.UpdateCount;

        session.Publish(ProcessFixtures.Snapshot());
        session.Publish(ProcessFixtures.Snapshot());
        session.Publish(ProcessFixtures.Snapshot());
        Assert.Single(queue);
        while (queue.TryDequeue(out var action))
        {
            action();
        }

        Assert.Equal(updates + 1, page.UpdateCount);
    }

    [Fact]
    public void Columns_come_from_the_settings_in_order_and_unknown_keys_are_skipped()
    {
        var (session, page) = Create(new PageFakeOptions
        {
            Settings = Settings(d => d.ProcessColumns = ["cpu", "threads", "bogus", "user", "io-read"]),
        });
        using (session)
        using (page)
        {
            Assert.Equal([ProcessColumn.Name, ProcessColumn.Cpu, ProcessColumn.Threads, ProcessColumn.User,
                ProcessColumn.IoRead], page.Table.Layout.Columns);
            Assert.True(page.ColumnOptions.Single(o => o.Column == ProcessColumn.Threads).IsVisible);
            Assert.False(page.ColumnOptions.Single(o => o.Column == ProcessColumn.Pid).IsVisible);
            Assert.DoesNotContain(page.ColumnOptions, o => o.Column == ProcessColumn.Name);
        }
    }

    [Fact]
    public void Showing_a_column_is_saved_to_the_settings()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.ColumnOptions.Single(o => o.Column == ProcessColumn.Handles).IsVisible = true;
            page.ColumnOptions.Single(o => o.Column == ProcessColumn.Pid).IsVisible = false;

            Assert.Equal(["name", "cpu", "memory", "handles"], session.Settings.Display.ProcessColumns);
            Assert.Equal([ProcessColumn.Name, ProcessColumn.Cpu, ProcessColumn.Memory, ProcessColumn.Handles],
                page.Table.Layout.Columns);
            Assert.Equal(2, session.SettingsApplied);
        }
    }

    [Fact]
    public void Columns_edited_elsewhere_apply_live()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var settings = session.Settings;
            settings.Display.ProcessColumns = ["name", "path"];
            session.ApplySettings(settings);

            Assert.Equal([ProcessColumn.Name, ProcessColumn.Path], page.Table.Layout.Columns);
            Assert.True(page.ColumnOptions.Single(o => o.Column == ProcessColumn.Path).IsVisible);
            Assert.False(page.ColumnOptions.Single(o => o.Column == ProcessColumn.Cpu).IsVisible);
        }
    }

    [Fact]
    public void Grouped_rows_expand_to_their_processes()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var table = page.Table;
            Assert.Equal(ProcessListMode.Grouped, table.Mode);
            var firefox = table.Rows.Single(r => r.Name == "firefox");
            Assert.Equal("×3", firefox.CountText);
            Assert.True(firefox.IsExpandable);
            Assert.False(firefox.IsExpanded);
            Assert.Equal(10.1, firefox.CpuPercent, 9);

            table.ToggleExpandCommand.Execute(firefox);

            var index = table.Rows.ToList().FindIndex(r => r.Name == "firefox" && r.IsGroup);
            Assert.True(table.Rows[index].IsExpanded);
            Assert.Equal([1200, 1210, 1220], table.Rows.Skip(index + 1).Take(3).Select(r => r.ProcessId));
            Assert.All(table.Rows.Skip(index + 1).Take(3), r => Assert.Equal(1, r.Depth));
            Assert.False(table.Rows.Single(r => r.Name == "sshd").IsExpandable);

            table.ToggleExpandCommand.Execute(table.Rows[index]);
            Assert.Single(table.Rows, r => r.Name == "firefox");
        }
    }

    [Fact]
    public void Switching_between_flat_and_grouped_is_saved_but_tree_is_not()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.Table.SetModeCommand.Execute(ProcessListMode.Flat);
            Assert.False(session.Settings.Display.GroupProcesses);
            Assert.Equal(ProcessFixtures.Processes().Length, page.Table.Rows.Count);

            page.Table.SetModeCommand.Execute(ProcessListMode.Tree);
            Assert.Equal(ProcessListMode.Tree, page.Table.Mode);
            Assert.False(session.Settings.Display.GroupProcesses);
            Assert.Equal(1, session.SettingsApplied);

            page.Table.SetModeCommand.Execute(ProcessListMode.Grouped);
            Assert.True(session.Settings.Display.GroupProcesses);
        }
    }

    [Fact]
    public void Flat_mode_from_the_settings()
    {
        var (session, page) = Create(new PageFakeOptions { Settings = Settings(d => d.GroupProcesses = false) });
        using (session)
        using (page)
        {
            Assert.Equal(ProcessListMode.Flat, page.Table.Mode);
            Assert.Equal(3, page.Table.Rows.Count(r => r.Name == "firefox"));
        }
    }

    [Fact]
    public void Tree_nests_processes_under_their_parents()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var table = page.Table;
            table.SetModeCommand.Execute(ProcessListMode.Tree);
            table.SortCommand.Execute(ProcessColumn.Pid);
            Assert.Equal(ProcessColumn.Pid, table.SortColumn);
            Assert.False(table.SortDescending);

            var rows = table.Rows;
            Assert.Equal(["systemd", "sshd", "plasmashell", "firefox", "firefox", "firefox", "rider", "dotnet",
                "konsole", "bash", "htop", "late-daemon", "orphan-worker"], rows.Select(r => r.Name));
            Assert.Equal([0, 1, 1, 2, 3, 3, 2, 3, 2, 3, 4, 1, 0], rows.Select(r => r.Depth));
            Assert.True(rows[0].IsExpandable);
            Assert.False(rows[1].IsExpandable);

            // Collapsing plasmashell hides its whole subtree.
            table.ToggleExpandCommand.Execute(rows[2]);
            Assert.Equal(["systemd", "sshd", "plasmashell", "late-daemon", "orphan-worker"],
                table.Rows.Select(r => r.Name));
            Assert.False(table.Rows[2].IsExpanded);
        }
    }

    [Fact]
    public void Tree_filter_keeps_the_ancestors_of_a_match()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.Table.SetModeCommand.Execute(ProcessListMode.Tree);
            page.Table.FilterText = "htop";

            Assert.Equal(["systemd", "plasmashell", "konsole", "bash", "htop"], page.Table.Rows.Select(r => r.Name));
        }
    }

    [Theory]
    [InlineData("rider", new[] { "rider" })]
    [InlineData("/usr/share/dotnet", new[] { "dotnet" })]
    [InlineData("ROOT", new[] { "late-daemon", "sshd", "systemd" })]
    [InlineData("150", new[] { "dotnet" })]
    public void Filter_matches_name_path_user_or_pid(string filter, string[] expected)
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.Table.FilterText = filter;
            Assert.Equal(expected, page.Table.Rows.Select(r => r.Name).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Every_column_sorts_and_toggles_direction()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var table = page.Table;
            table.SetModeCommand.Execute(ProcessListMode.Flat);
            foreach (var column in ProcessColumns.All)
            {
                if (table.SortColumn != column)
                {
                    table.SortCommand.Execute(column);
                }

                var descending = table.SortDescending;
                AssertSorted(table.Rows, column, descending);
                Assert.True(table.Headers.All[(int)column].IsSorted);
                Assert.EndsWith(descending ? "↓" : "↑", table.Headers.All[(int)column].Text, StringComparison.Ordinal);

                table.SortCommand.Execute(column);
                Assert.Equal(!descending, table.SortDescending);
                AssertSorted(table.Rows, column, !descending);
            }
        }
    }

    private static void AssertSorted(IReadOnlyList<ProcessRowViewModel> rows, ProcessColumn column, bool descending)
    {
        for (var i = 1; i < rows.Count; i++)
        {
            var order = CompareBy(column, rows[i - 1], rows[i]);
            Assert.True(descending ? order >= 0 : order <= 0,
                $"{column} {(descending ? "desc" : "asc")}: {rows[i - 1].Name} before {rows[i].Name}");
        }
    }

    private static int CompareBy(ProcessColumn column, ProcessRowViewModel a, ProcessRowViewModel b)
    {
        if (column == ProcessColumn.Name)
        {
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        if (ProcessColumns.Spec(column).IsText)
        {
            return string.Compare(a.TextValue(column), b.TextValue(column), StringComparison.OrdinalIgnoreCase);
        }

        // Unknown sorts as the smallest value.
        static double Known(double value) => double.IsNaN(value) ? double.NegativeInfinity : value;
        return Known(a.Value(column)).CompareTo(Known(b.Value(column)));
    }

    [Fact]
    public void Status_dots_mark_new_processes_and_high_cpu()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var rows = page.Table.Rows;
            Assert.True(rows.Single(r => r.Name == "htop").IsNew);       // started 8 s ago
            Assert.True(rows.Single(r => r.Name == "dotnet").IsHot);     // 18.4 % of the machine
            Assert.True(rows.Single(r => r.Name == "firefox").IsHot);    // the group sums to 10.1 %
            Assert.False(rows.Single(r => r.Name == "rider").HasStatus);
        }
    }

    [Fact]
    public void Fields_the_platform_does_not_fill_show_dashes_in_rows_and_details()
    {
        const ProcessFields linuxWithoutIo = ProcessFixtures.AllFields & ~(ProcessFields.IoBytes | ProcessFields.HandleCount);
        var (session, page) = Create(EveryColumn(), ProcessFixtures.Snapshot(linuxWithoutIo));
        using (session)
        using (page)
        {
            var row = page.Table.Rows.Single(r => r.Name == "rider");
            Assert.Equal(SensorFormatter.NotAvailable, row.HandlesText);
            Assert.Equal(SensorFormatter.NotAvailable, row.IoReadText);
            Assert.Equal(SensorFormatter.NotAvailable, row.IoWriteText);
            Assert.NotEqual(SensorFormatter.NotAvailable, row.MemoryText);
            Assert.NotEqual(SensorFormatter.NotAvailable, row.ThreadsText);

            Assert.True(page.ShowProcess(1300));
            Assert.Equal(SensorFormatter.NotAvailable, page.Details.HandlesText);
            Assert.Equal(SensorFormatter.NotAvailable, page.Details.IoReadText);
            Assert.Equal("90", page.Details.ThreadsText);
        }
    }

    [Fact]
    public void Row_texts_use_the_shared_formatter()
    {
        var (session, page) = Create(EveryColumn());
        using (session)
        using (page)
        {
            var dotnet = page.Table.Rows.Single(r => r.Name == "dotnet");
            Assert.Equal("18.4 %", dotnet.CpuText);
            Assert.Equal("900.0 MiB", dotnet.MemoryText);
            Assert.Equal("1.2 GiB", dotnet.WorkingSetText);
            Assert.Equal("8.6 MiB/s", dotnet.IoWriteText);
            Assert.Equal("/usr/share/dotnet/dotnet", dotnet.PathText);
            Assert.Equal("flo", dotnet.UserText);
        }
    }

    [Fact]
    public void ShowProcess_clears_a_hiding_filter_expands_the_group_and_opens_details()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.Table.FilterText = "rider";

            Assert.True(page.ShowProcess(1210));

            Assert.Equal("", page.Table.FilterText);
            Assert.Equal(1210, page.Table.SelectedRow?.ProcessId);
            Assert.False(page.Table.SelectedRow?.IsGroup);
            Assert.True(page.Table.Rows.Single(r => r.IsGroup && r.Name == "firefox").IsExpanded);
            Assert.True(page.IsDetailsOpen);
            Assert.Equal("1210", page.Details.PidText);
            Assert.Equal("firefox · 1200", page.Details.ParentText);
            Assert.Equal("×3", page.Details.GroupCountText);
        }
    }

    [Fact]
    public void ShowProcess_in_tree_mode_expands_the_ancestors()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.Table.SetModeCommand.Execute(ProcessListMode.Tree);
            page.Table.ToggleExpandCommand.Execute(page.Table.Rows.Single(r => r.Name == "plasmashell"));
            Assert.DoesNotContain(page.Table.Rows, r => r.Name == "htop");

            Assert.True(page.ShowProcess(1620));
            Assert.Equal("htop", page.Table.SelectedRow?.Name);
        }
    }

    [Fact]
    public void ShowProcess_of_an_unknown_pid_returns_false()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.False(page.ShowProcess(99999));
            Assert.False(page.IsDetailsOpen);
        }
    }

    [Fact]
    public void Details_show_the_facts_of_the_selected_process()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.ShowProcess(1500);
            var details = page.Details;

            Assert.Equal("dotnet", details.Name);
            Assert.Equal("rider · 1300", details.ParentText);
            Assert.Equal("flo", details.UserText);
            Assert.Equal("/usr/share/dotnet/dotnet", details.PathText);
            Assert.EndsWith(" · 12 min ago", details.StartedText, StringComparison.Ordinal);
            Assert.Equal("0:12:00", details.RunningText);
            Assert.Equal("18.4 %", details.CpuText);
            Assert.Equal("44", details.ThreadsText);
            Assert.Equal("120", details.HandlesText);
            Assert.Equal("/usr/share/dotnet/dotnet build HELM.slnx -c Release", details.CommandLineText);
            Assert.True(details.HasCommandLine);

            // A process whose command line could not be read (null): unavailable, not empty, and not copyable.
            page.ShowProcess(1300);
            Assert.Equal(SensorFormatter.NotAvailable, details.CommandLineText);
            Assert.False(details.HasCommandLine);
        }
    }

    [Fact]
    public void Details_graphs_read_the_application_group_from_the_process_history()
    {
        var history = new ProcessesFakeHistory(ProcessFixtures.Time, "/usr/bin/firefox");
        var (session, page) = Create(new PageFakeOptions { ProcessHistory = history });
        using (session)
        using (page)
        {
            page.ShowProcess(1220);

            Assert.True(page.Details.HasHistory);
            var reader = Assert.IsType<ProcessGroupHistory>(page.Details.History);
            Assert.Equal("/usr/bin/firefox", reader.GroupKey);
            Assert.Equal(ProcessGroupHistory.CpuSensor, page.Details.CpuSensor);
            var points = new Core.History.HistoryPoint[16];
            Assert.True(reader.Read(ProcessGroupHistory.MemorySensor, ProcessFixtures.Time - TimeSpan.FromMinutes(1),
                ProcessFixtures.Time, TimeSpan.FromSeconds(10), points) > 0);
            Assert.Equal(0, reader.Read(new SensorId("cpu/utilization"), ProcessFixtures.Time.AddMinutes(-1),
                ProcessFixtures.Time, TimeSpan.FromSeconds(10), points));

            // Another application without history: the drawer explains instead of drawing an empty graph.
            page.ShowProcess(1300);
            Assert.False(page.Details.HasHistory);
            Assert.Contains("No history", page.Details.NoHistoryText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Actions_are_hidden_without_process_control()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.ShowProcess(1500);
            Assert.False(page.CanControl);
            Assert.False(page.CanAct);

            page.RequestEndCommand.Execute(null);
            Assert.Null(page.PendingAction);
        }
    }

    [Fact]
    public void Ending_a_process_needs_confirmation_and_reports_success()
    {
        var control = new ProcessesFakeControl();
        var (session, page) = Create(new PageFakeOptions { ProcessControl = control });
        using (session)
        using (page)
        {
            page.ShowProcess(1500);
            Assert.True(page.CanAct);

            page.RequestEndCommand.Execute(null);
            Assert.True(page.IsConfirming);
            Assert.Equal("End dotnet (1500)? Unsaved work in it is lost.", page.ConfirmText);
            Assert.Empty(control.Terminated);

            page.ConfirmActionCommand.Execute(null);
            var start = ProcessFixtures.Processes().Single(p => p.ProcessId == 1500).StartTimeTicks;
            Assert.Equal([(1500, start)], control.Terminated);
            Assert.False(page.IsConfirming);
            Assert.False(page.ActionFailed);
            Assert.Equal("Ended dotnet (1500).", page.ActionMessage);

            // The next sample no longer has it: the drawer keeps the last facts, marked as ended, without actions.
            session.Publish(ProcessFixtures.Without(1500));
            Assert.True(page.IsDetailsOpen);
            Assert.True(page.Details.HasExited);
            Assert.False(page.CanAct);
        }
    }

    [Fact]
    public void A_failed_action_shows_the_platform_message()
    {
        var control = new ProcessesFakeControl { Succeeds = false, Failure = "Access is denied." };
        var (session, page) = Create(new PageFakeOptions { ProcessControl = control });
        using (session)
        using (page)
        {
            page.ShowProcess(1);
            page.RequestEndCommand.Execute(null);
            page.ConfirmActionCommand.Execute(null);

            Assert.True(page.ActionFailed);
            Assert.Equal("Access is denied.", page.ActionMessage);
            Assert.True(page.HasActionMessage);
        }
    }

    [Fact]
    public void A_failure_without_a_message_still_says_what_failed()
    {
        var control = new ProcessesFakeControl { Succeeds = false };
        var (session, page) = Create(new PageFakeOptions { ProcessControl = control });
        using (session)
        using (page)
        {
            page.ShowProcess(410);
            page.RequestPriorityCommand.Execute(ProcessPriority.High);
            page.ConfirmActionCommand.Execute(null);

            Assert.Equal("Could not change the priority of sshd (410).", page.ActionMessage);
        }
    }

    [Fact]
    public void Setting_the_priority_asks_first_and_cancel_does_nothing()
    {
        var control = new ProcessesFakeControl();
        var (session, page) = Create(new PageFakeOptions { ProcessControl = control });
        using (session)
        using (page)
        {
            page.ShowProcess(1300);
            page.RequestPriorityCommand.Execute(ProcessPriority.BelowNormal);
            Assert.Equal("Set the priority of rider (1300) to Below normal?", page.ConfirmText);
            Assert.Equal("Set priority", page.ConfirmButtonText);

            page.CancelActionCommand.Execute(null);
            Assert.False(page.IsConfirming);
            Assert.Empty(control.Priorities);

            page.RequestPriorityCommand.Execute(ProcessPriority.High);
            page.ConfirmActionCommand.Execute(null);
            Assert.Equal([(1300, ProcessPriority.High)], control.Priorities);
            Assert.Equal("Priority of rider (1300) set to High.", page.ActionMessage);
        }
    }

    [Fact]
    public void Selecting_another_process_drops_a_pending_confirmation()
    {
        var control = new ProcessesFakeControl();
        var (session, page) = Create(new PageFakeOptions { ProcessControl = control });
        using (session)
        using (page)
        {
            page.ShowProcess(1500);
            page.RequestEndCommand.Execute(null);

            page.ShowProcess(1300);

            Assert.False(page.IsConfirming);
            Assert.Equal("rider", page.Details.Name);
        }
    }

    [Fact]
    public void Closing_the_drawer_clears_the_selection()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.ShowProcess(1500);
            page.CloseDetailsCommand.Execute(null);

            Assert.False(page.IsDetailsOpen);
            Assert.Null(page.Table.SelectedRow);
            Assert.Null(page.Details.Process);
        }
    }

    [Fact]
    public void Selection_and_details_follow_new_samples()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            page.ShowProcess(1300);
            var updated = ProcessFixtures.Processes()
                .Select(p => p.ProcessId == 1300 ? p with { CpuPercent = 42 } : p)
                .ToArray();
            session.Publish(new ProcessSnapshot(ProcessFixtures.Time.AddSeconds(2), ProcessFixtures.AllFields, updated));

            Assert.Equal(1300, page.Table.SelectedRow?.ProcessId);
            Assert.Equal("42.0 %", page.Details.CpuText);
        }
    }
}
