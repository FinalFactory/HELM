using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.Formatting;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.App.Views.Processes;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>Processes with the Task-Manager-level values (<see cref="ProcessExtendedInfo"/>).</summary>
internal static class ExtendedFixtures
{
    public const ProcessFields AllFields = SyntheticProcesses.Fields | ProcessFields.Network;

    private const double MiB = 1024 * 1024;

    public static readonly DateTimeOffset Time = ProcessFixtures.Time;

    public static ProcessInfo Process(int pid, string name, double cpu = 1, double privateMiB = 100,
        double privateDeltaMiB = 0, string? group = null, ProcessExtendedInfo? extended = null,
        ProcessFields unavailable = ProcessFields.None, string? user = "flo", string? commandLine = null,
        int threads = 10) =>
        new(pid, 1, (Time - TimeSpan.FromHours(1)).UtcTicks + pid, name, "C:\\Apps\\" + name + ".exe", user,
            group ?? name, cpu, (ulong)(privateMiB * 1.3 * MiB), (ulong)(privateMiB * MiB), threads, 200,
            cpu * 10_000, cpu * 1_000, commandLine ?? "\"C:\\Apps\\" + name + ".exe\" --pid " + pid,
            unavailable, extended ?? Extended(privateDeltaMiB));

    public static ProcessExtendedInfo Extended(double privateDeltaMiB = 0, double peakMiB = 400,
        string? engine = "3D", double gpu = 5, double networkBytes = 125_000) => new()
    {
        CpuTime = TimeSpan.FromSeconds(90),
        PeakWorkingSetBytes = (ulong)(peakMiB * MiB),
        PrivateBytesDelta = (long)(privateDeltaMiB * MiB),
        WorkingSetDelta = (long)(privateDeltaMiB * MiB),
        PageFaultRate = 120,
        CommitBytes = (ulong)(150 * MiB),
        PagedPoolBytes = (ulong)(0.5 * MiB),
        NonPagedPoolBytes = 40 * 1024,
        BasePriority = 8,
        SessionId = 1,
        IoOtherRate = 2_000,
        IoReadOperationRate = 12,
        IoWriteOperationRate = 4,
        IoOtherOperationRate = 30,
        Status = Core.Processes.ProcessStatus.Running,
        GdiObjects = 300,
        UserObjects = 120,
        GpuPercent = gpu,
        GpuEngine = engine,
        GpuDedicatedBytes = (ulong)(256 * MiB),
        GpuSharedBytes = (ulong)(32 * MiB),
        NetworkReceiveRate = networkBytes * 0.8,
        NetworkSendRate = networkBytes * 0.2,
        IsElevated = false,
        Architecture = ProcessArchitecture.X64,
        Description = DescriptionFor(engine),
    };

    public static ProcessSnapshot Snapshot(ProcessFields fields, params ProcessInfo[] processes) =>
        new(Time, fields, processes);

    /// <summary>
    /// <paramref name="samples"/> process lists 2 s apart, ending at <see cref="Time"/>; at sample i each process has
    /// its private memory plus i × its growth per sample (the processes' <c>privateDeltaMiB</c>).
    /// </summary>
    public static IEnumerable<ProcessSnapshot> Series(int samples, ProcessFields fields, params ProcessInfo[] processes)
    {
        for (var i = 0; i < samples; i++)
        {
            var at = i;
            yield return new ProcessSnapshot(Time - TimeSpan.FromSeconds(2 * (samples - 1 - i)), fields,
                [.. processes.Select(p => p with
                {
                    PrivateBytes = (ulong)Math.Max(0, (long)p.PrivateBytes + at * (p.Extended?.PrivateBytesDelta ?? 0)),
                })]);
        }
    }

    /// <summary>The demo's list with network traffic for a few applications, as an elevated Windows session reports it.</summary>
    public static ProcessSnapshot Demo(DateTimeOffset time)
    {
        var demo = SyntheticProcesses.Create(time, 42, 0);
        return new ProcessSnapshot(time, AllFields, demo.Processes
            .Select(p => p with
            {
                Extended = p.Extended! with
                {
                    NetworkReceiveRate = p.Name switch
                    {
                        "Firefox" => 420_000,
                        "Steam" => 2_600_000,
                        "git" => 180_000,
                        _ => 0,
                    },
                    NetworkSendRate = p.Name is "Firefox" or "git" ? 24_000 : 0,
                },
            })
            .ToArray());
    }

    private static string DescriptionFor(string? engine) => engine is null ? "Worker" : "Demo application";
}

/// <summary>The Task-Manager-level columns: values, units, sums, dashes, trend, estimates and the drawer.</summary>
public sealed class ProcessesExtendedColumnsTests
{
    private static readonly ProcessColumnLayout EveryColumn = new(ProcessColumns.All);

    private static ProcessTableViewModel Table(ProcessListMode mode, ProcessFields fields, params ProcessInfo[] processes)
    {
        // Every column shown: the table computes only shown (and sorted) columns.
        var table = new ProcessTableViewModel { Mode = mode, Layout = EveryColumn };
        table.Update(ExtendedFixtures.Snapshot(fields, processes));
        return table;
    }

    [Fact]
    public void Every_column_has_a_stable_unique_key_and_a_section()
    {
        var keys = ProcessColumns.All.Select(ProcessColumns.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(Enum.GetValues<ProcessColumn>().Length, keys.Count);
        foreach (var column in ProcessColumns.All)
        {
            Assert.True(ProcessColumns.TryParse(ProcessColumns.Key(column).ToUpperInvariant(), out var parsed));
            Assert.Equal(column, parsed);
        }

        // Keys persisted by earlier versions keep their meaning.
        Assert.Equal(["name", "pid", "cpu", "memory", "working-set", "threads", "handles", "io-read", "io-write",
            "user", "path"], new[]
            {
                ProcessColumn.Name, ProcessColumn.Pid, ProcessColumn.Cpu, ProcessColumn.Memory,
                ProcessColumn.WorkingSet, ProcessColumn.Threads, ProcessColumn.Handles, ProcessColumn.IoRead,
                ProcessColumn.IoWrite, ProcessColumn.User, ProcessColumn.Path,
            }.Select(ProcessColumns.Key));

        // The runtime switches the expensive GUI object counts by these keys.
        Assert.Equal("user-objects", ProcessColumns.Key(ProcessColumn.UserObjects));
        Assert.Equal("gdi-objects", ProcessColumns.Key(ProcessColumn.GdiObjects));
        Assert.Equal([ProcessColumn.UserObjects, ProcessColumn.GdiObjects],
            ProcessColumns.All.Where(c => ProcessColumns.Spec(c).IsExpensive));
        Assert.Equal(5, ProcessColumns.All.Skip(1).Select(c => ProcessColumns.Spec(c).Section).Distinct().Count());
    }

    [Fact]
    public void Extended_values_are_formatted_in_their_units()
    {
        var table = Table(ProcessListMode.Flat, ExtendedFixtures.AllFields, ExtendedFixtures.Process(10, "app"));
        var row = table.Rows.Single();

        Assert.Equal("0:01:30", row.CellText(ProcessColumn.CpuTime));
        Assert.Equal("400.0 MiB", row.CellText(ProcessColumn.PeakWorkingSet));
        Assert.Equal("150.0 MiB", row.CellText(ProcessColumn.CommitSize));
        Assert.Equal("512.0 KiB", row.CellText(ProcessColumn.PagedPool));
        Assert.Equal("40.0 KiB", row.CellText(ProcessColumn.NonPagedPool));
        Assert.Equal("120/s", row.CellText(ProcessColumn.PageFaults));
        Assert.Equal("8", row.CellText(ProcessColumn.BasePriority));
        Assert.Equal("1", row.CellText(ProcessColumn.SessionId));
        Assert.Equal("Running", row.CellText(ProcessColumn.Status));
        Assert.Equal("300", row.CellText(ProcessColumn.GdiObjects));
        Assert.Equal("120", row.CellText(ProcessColumn.UserObjects));
        Assert.Equal("5.0 %", row.CellText(ProcessColumn.Gpu));
        Assert.Equal("3D", row.CellText(ProcessColumn.GpuEngine));
        Assert.Equal("256.0 MiB", row.CellText(ProcessColumn.GpuDedicatedMemory));
        Assert.Equal("1.00 Mbit/s", row.CellText(ProcessColumn.Network)); // 125 kB/s in the default bit/s
        Assert.Equal("10.7 KiB/s", row.CellText(ProcessColumn.Disk));     // 10 000 + 1 000 B/s
        Assert.Equal("12/s", row.CellText(ProcessColumn.IoReadOperations));
        Assert.Equal("x64", row.CellText(ProcessColumn.Platform));
        Assert.Equal("No", row.CellText(ProcessColumn.Elevated));
        Assert.Equal("Demo application", row.CellText(ProcessColumn.Description));
        Assert.Equal("\"C:\\Apps\\app.exe\" --pid 10", row.CellText(ProcessColumn.CommandLine));
    }

    [Fact]
    public void Only_shown_and_sorted_columns_are_computed_and_a_shown_column_fills_in()
    {
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Flat }; // name, pid, CPU, memory
        table.Update(ExtendedFixtures.Snapshot(ExtendedFixtures.AllFields, ExtendedFixtures.Process(1, "app")));
        var row = table.Rows.Single();
        Assert.True(double.IsNaN(row.Value(ProcessColumn.Threads)));

        table.Layout = table.Layout.With(ProcessColumn.Threads, true);

        Assert.Same(row, table.Rows.Single());
        Assert.Equal(10, row.Value(ProcessColumn.Threads));
        Assert.True(row.HasChanged(ProcessColumn.Threads));

        // Sorting by a hidden column computes it for the order.
        table.SortCommand.Execute(ProcessColumn.Handles);
        Assert.Equal(200, row.Value(ProcessColumn.Handles));
    }

    [Fact]
    public void Without_extended_values_the_new_columns_show_dashes_not_zeros()
    {
        var plain = new ProcessInfo(1, 0, 1, "old", null, null, "old", 1, 100, 100, 1, 1, 0, 0);
        var table = Table(ProcessListMode.Flat, ExtendedFixtures.AllFields, plain);
        var row = table.Rows.Single();

        foreach (var column in ProcessColumns.All.Where(c => ProcessColumns.Spec(c).NeedsExtended))
        {
            Assert.Equal(SensorFormatter.NotAvailable, row.CellText(column));
        }

        // The trend comes from private memory over samples, not from the extended record: one sample is "new".
        Assert.Equal(ProcessTrend.New, row.MemoryTrend);
        Assert.NotEqual(SensorFormatter.NotAvailable, row.CellText(ProcessColumn.Memory));
    }

    [Fact]
    public void Group_rows_sum_additive_columns_and_dash_the_others()
    {
        var table = Table(ProcessListMode.Grouped, ExtendedFixtures.AllFields,
            ExtendedFixtures.Process(10, "chrome", cpu: 2, privateMiB: 300, privateDeltaMiB: 3, threads: 30,
                extended: ExtendedFixtures.Extended(3, peakMiB: 500, engine: "3D")),
            ExtendedFixtures.Process(11, "chrome", cpu: 1, privateMiB: 200, privateDeltaMiB: -1, threads: 20,
                extended: ExtendedFixtures.Extended(-1, peakMiB: 260, engine: "VideoDecode")),
            ExtendedFixtures.Process(12, "notepad", cpu: 0.1, privateMiB: 10));
        var chrome = table.Rows.Single(r => r.Name == "chrome");

        Assert.Equal(2, chrome.Count);
        Assert.Equal(3, chrome.Value(ProcessColumn.Cpu), 9);
        Assert.Equal(50, chrome.Value(ProcessColumn.Threads));
        Assert.Equal("500.0 MiB", chrome.CellText(ProcessColumn.Memory));
        Assert.Equal(180, chrome.Value(ProcessColumn.CpuTime), 9);             // 90 s each
        Assert.Equal(ProcessTrend.New, chrome.MemoryTrend); // one sample: no trend yet, no arrow
        Assert.Equal("new", chrome.CellText(ProcessColumn.MemoryTrend));
        Assert.Equal("flo", chrome.CellText(ProcessColumn.User));             // shared
        Assert.Equal("Running", chrome.CellText(ProcessColumn.Status));       // shared
        Assert.Equal("x64", chrome.CellText(ProcessColumn.Platform));         // shared

        // Not additive, or different per process: a dash that says why.
        Assert.Equal(SensorFormatter.NotAvailable, chrome.CellText(ProcessColumn.PeakWorkingSet));
        Assert.Equal(SensorFormatter.NotAvailable, chrome.CellText(ProcessColumn.GpuEngine));
        Assert.Equal(SensorFormatter.NotAvailable, chrome.CellText(ProcessColumn.CommandLine));
        Assert.Contains("expand", chrome.CellToolTip(ProcessColumn.PeakWorkingSet), StringComparison.Ordinal);
        Assert.Contains("Differs", chrome.CellToolTip(ProcessColumn.CommandLine), StringComparison.Ordinal);

        // A single process shows its own values.
        var notepad = table.Rows.Single(r => r.Name == "notepad");
        Assert.Equal("400.0 MiB", notepad.CellText(ProcessColumn.PeakWorkingSet));
        Assert.Equal("3D", notepad.CellText(ProcessColumn.GpuEngine));
    }

    [Fact]
    public void A_value_that_could_not_be_read_for_one_process_is_a_dash_and_left_out_of_sums()
    {
        // pid 11's private memory was not readable (another user's process): its 0 is not a value.
        var table = Table(ProcessListMode.Grouped, ExtendedFixtures.AllFields,
            ExtendedFixtures.Process(10, "svc", privateMiB: 100),
            ExtendedFixtures.Process(11, "svc", privateMiB: 0, unavailable: ProcessFields.PrivateBytes),
            ExtendedFixtures.Process(20, "locked", privateMiB: 0, unavailable: ProcessFields.PrivateBytes));

        Assert.Equal("100.0 MiB", table.Rows.Single(r => r.Name == "svc").CellText(ProcessColumn.Memory));
        Assert.Equal(SensorFormatter.NotAvailable, table.Rows.Single(r => r.Name == "locked").CellText(ProcessColumn.Memory));

        table.Mode = ProcessListMode.Flat;
        Assert.Equal(SensorFormatter.NotAvailable, table.Rows.Single(r => r.ProcessId == 11).CellText(ProcessColumn.Memory));
        Assert.Equal(SensorFormatter.NotAvailable, table.Rows.Single(r => r.ProcessId == 11).CellText(ProcessColumn.MemoryTrend));
    }

    [Fact]
    public void Memory_trend_shows_growth_and_shrinking_over_several_samples()
    {
        var table = new ProcessTableViewModel { Mode = ProcessListMode.Flat, Layout = EveryColumn };
        foreach (var snapshot in ExtendedFixtures.Series(5, ExtendedFixtures.AllFields,
                     ExtendedFixtures.Process(1, "grows", privateMiB: 400, privateDeltaMiB: 12),
                     ExtendedFixtures.Process(2, "shrinks", privateMiB: 400, privateDeltaMiB: -6),
                     ExtendedFixtures.Process(3, "noise", privateMiB: 400, privateDeltaMiB: 0.01),
                     // 0.25 % per minute of 8 GiB is 20 MiB/min: 2 MiB per 2 s (60 MiB/min) grows, 0.1 MiB does not.
                     ExtendedFixtures.Process(4, "large", privateMiB: 8192, privateDeltaMiB: 0.1)))
        {
            table.Update(snapshot);
        }

        ProcessRowViewModel Row(string name) => table.Rows.Single(r => r.Name == name);

        Assert.Equal(ProcessTrend.Up, Row("grows").MemoryTrend);
        Assert.Equal(ProcessCellEmphasis.Up, Row("grows").Emphasis(ProcessColumn.MemoryTrend));
        Assert.Equal("+360.0 MiB/min", Row("grows").CellText(ProcessColumn.MemoryTrend));
        Assert.Equal("Growing: private memory +360.0 MiB/min over the last 8.0 s (5 samples).",
            Row("grows").CellToolTip(ProcessColumn.MemoryTrend));
        Assert.Equal(ProcessTrend.Down, Row("shrinks").MemoryTrend);
        Assert.Equal("−180.0 MiB/min", Row("shrinks").CellText(ProcessColumn.MemoryTrend));
        Assert.Equal(ProcessTrend.Flat, Row("noise").MemoryTrend);
        Assert.Equal("", Row("noise").CellText(ProcessColumn.MemoryTrend)); // the flat mark says it
        Assert.Contains("reads steady", Row("noise").CellToolTip(ProcessColumn.MemoryTrend), StringComparison.Ordinal);
        Assert.Equal(ProcessTrend.Flat, Row("large").MemoryTrend);

        // Sorting by the trend: growing first, then steady (no detectable change: sorts as 0, whatever its noisy
        // slope), then shrinking.
        Assert.Equal(0, Row("noise").Value(ProcessColumn.MemoryTrend));
        Assert.Equal(0, Row("large").Value(ProcessColumn.MemoryTrend));
        table.SortCommand.Execute(ProcessColumn.MemoryTrend);
        Assert.True(table.SortDescending);
        Assert.Equal("grows", table.Rows[0].Name);
        Assert.Equal([ProcessTrend.Flat, ProcessTrend.Flat], table.Rows.Skip(1).Take(2).Select(static r => r.MemoryTrend));
        Assert.Equal("shrinks", table.Rows[^1].Name);
    }

    [Fact]
    public void A_group_trend_follows_its_total_when_processes_start_and_exit()
    {
        var table = new ProcessTableViewModel
        {
            Mode = ProcessListMode.Grouped, AllowExpand = true,
            Layout = ProcessColumnLayout.FromKeys(["name", "memory", "memory-trend"]),
        };
        var steady = new[]
        {
            ExtendedFixtures.Process(10, "brave", privateMiB: 400, group: "brave"),
            ExtendedFixtures.Process(11, "brave", privateMiB: 300, group: "brave"),
        };
        var opened = ExtendedFixtures.Process(12, "brave", privateMiB: 150, group: "brave");
        for (var i = 0; i < 5; i++)
        {
            // A new renderer from the fourth sample on; the others do not move. Members' own trends sum to zero.
            ProcessInfo[] list = i < 3 ? steady : [.. steady, opened];
            table.Update(new ProcessSnapshot(ExtendedFixtures.Time + TimeSpan.FromSeconds(2 * i), ExtendedFixtures.AllFields,
                list));
        }

        var brave = table.Rows.Single(r => r.IsGroup);
        Assert.Equal(ProcessTrend.Up, brave.MemoryTrend);
        table.ToggleExpand(brave);
        Assert.Equal(ProcessTrend.New, table.Rows.Single(r => !r.IsGroup && r.ProcessId == 12).MemoryTrend);
        Assert.Equal(ProcessTrend.Flat, table.Rows.Single(r => !r.IsGroup && r.ProcessId == 10).MemoryTrend);

        // The 300 MiB renderer exits: the application shrinks although no remaining process does.
        for (var i = 5; i < 10; i++)
        {
            table.Update(new ProcessSnapshot(ExtendedFixtures.Time + TimeSpan.FromSeconds(2 * i), ExtendedFixtures.AllFields,
                i < 7 ? [.. steady, opened] : [steady[0], opened]));
        }

        Assert.Equal(ProcessTrend.Down, table.Rows.Single(r => r.IsGroup).MemoryTrend);
    }

    [Fact]
    public void Network_without_per_process_traffic_is_a_dash_that_explains_why()
    {
        var table = Table(ProcessListMode.Flat, ExtendedFixtures.AllFields & ~ProcessFields.Network,
            ExtendedFixtures.Process(1, "app"));
        var row = table.Rows.Single();

        Assert.Equal(SensorFormatter.NotAvailable, row.CellText(ProcessColumn.Network));
        Assert.Equal(table.NetworkUnavailableText, row.CellToolTip(ProcessColumn.Network));
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("administrator", row.CellToolTip(ProcessColumn.Network), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_network_explanation_fits_the_platform()
    {
        Assert.Contains("administrator", ProcessColumns.TrafficUnavailableText("windows"), StringComparison.Ordinal);
        Assert.Contains("socket diagnostics", ProcessColumns.TrafficUnavailableText("linux"), StringComparison.Ordinal);
        // On macOS elevation would not help, so the text must not suggest it.
        Assert.DoesNotContain("administrator", ProcessColumns.TrafficUnavailableText("macos"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Per-app traffic: the kernel tracing session could not start (access denied).",
            ProcessColumns.TrafficUnavailableText("windows",
                ["Firewall log is off.", "Per-app traffic: the kernel tracing session could not start (access denied)."]));
    }

    [Fact]
    public void The_disk_column_is_called_io_where_it_counts_all_io()
    {
        var all = ProcessColumns.DiskWording(countsAllIo: true);
        Assert.Equal("I/O", all.Title);
        Assert.Contains("network", all.Note, StringComparison.Ordinal);
        Assert.Equal("DISK", ProcessColumns.DiskWording(countsAllIo: false).Title);
        Assert.Equal(OperatingSystem.IsWindows() ? "I/O" : "DISK", ProcessColumns.Title(ProcessColumn.Disk));

        // Rates are named as rates in the chooser, so they are not taken for Task Manager's cumulative totals.
        Assert.Equal("I/O read bytes/s", ProcessColumns.DisplayName(ProcessColumn.IoRead));
        Assert.Equal("Page faults/s", ProcessColumns.DisplayName(ProcessColumn.PageFaults));
    }

    [Fact]
    public void Power_is_an_estimate_from_cpu_share_and_package_power()
    {
        var table = new ProcessTableViewModel
        {
            Mode = ProcessListMode.Flat, PackagePowerWatts = 120, Layout = EveryColumn,
        };
        table.Update(ExtendedFixtures.Snapshot(ExtendedFixtures.AllFields, ExtendedFixtures.Process(1, "busy", cpu: 25)));
        var row = table.Rows.Single();

        Assert.Equal("30.0 W", row.CellText(ProcessColumn.Power));
        Assert.StartsWith("Estimated: 25.0 % of the CPU × 120.0 W CPU package power",
            row.CellToolTip(ProcessColumn.Power), StringComparison.Ordinal);

        // No package power sensor: no estimate.
        table.PackagePowerWatts = double.NaN;
        table.Update(ExtendedFixtures.Snapshot(ExtendedFixtures.AllFields, ExtendedFixtures.Process(1, "busy", cpu: 25)));
        Assert.Equal(SensorFormatter.NotAvailable, table.Rows.Single().CellText(ProcessColumn.Power));
        Assert.Contains("package power sensor", table.Rows.Single().CellToolTip(ProcessColumn.Power), StringComparison.Ordinal);
    }

    [Fact]
    public void A_shown_column_goes_where_the_chooser_lists_it()
    {
        var layout = ProcessColumnLayout.FromKeys(["name", "cpu", "memory", "handles"]);

        Assert.Equal([ProcessColumn.Name, ProcessColumn.Cpu, ProcessColumn.Memory, ProcessColumn.WorkingSet,
            ProcessColumn.Handles], layout.With(ProcessColumn.WorkingSet, true).Columns);
        Assert.Equal([ProcessColumn.Name, ProcessColumn.Cpu, ProcessColumn.Gpu, ProcessColumn.Memory,
            ProcessColumn.Handles], layout.With(ProcessColumn.Gpu, true).Columns);
        Assert.Equal(ProcessColumn.GdiObjects, layout.With(ProcessColumn.GdiObjects, true).Columns[^1]);
    }

    [Fact]
    public void Details_show_every_extended_value_and_the_command_line()
    {
        using var session = new PageFakeSession();
        using var page = new ProcessesPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        foreach (var snapshot in ExtendedFixtures.Series(4, ExtendedFixtures.AllFields,
                     ExtendedFixtures.Process(10, "app", privateDeltaMiB: 8, commandLine: "app.exe --serve --port 8080")))
        {
            session.Publish(snapshot);
        }

        Assert.True(page.ShowProcess(10));

        var details = page.Details;
        Assert.Equal("app.exe --serve --port 8080", details.CommandLineText);
        Assert.True(details.HasCommandLine);
        Assert.Equal("400.0 MiB", details.Fact(ProcessColumn.PeakWorkingSet).Text);
        Assert.Equal("x64", details.Fact(ProcessColumn.Platform).Text);
        Assert.Equal("Running", details.Fact(ProcessColumn.Status).Text);
        // The trend column is hidden here; the drawer still has the trend (8 MiB per 2 s sample).
        Assert.DoesNotContain(ProcessColumn.MemoryTrend, page.Table.Layout.Columns);
        Assert.Equal("↑ +240.0 MiB/min", details.Fact(ProcessColumn.MemoryTrend).Text);
        Assert.True(details.Fact(ProcessColumn.MemoryTrend).IsWarn);
        Assert.Equal("3D", details.Fact(ProcessColumn.GpuEngine).Text);
        Assert.Equal(["USAGE", "MEMORY", "I/O", "IDENTITY", "ADVANCED"], details.Sections.Select(s => s.Title));
        Assert.DoesNotContain(details.Sections.SelectMany(s => s.Facts), f => f.Column is ProcessColumn.Name or
            ProcessColumn.Pid or ProcessColumn.Path or ProcessColumn.CommandLine or ProcessColumn.User);
    }

    [Fact]
    public async Task Block_in_firewall_asks_first_then_adds_the_rule()
    {
        var options = new PageFakeOptions
        {
            Firewall = new FirewallInfo("Windows Defender Firewall", true, true, false, []),
        };
        using var session = new PageFakeSession(options);
        session.Publish(ExtendedFixtures.Snapshot(ExtendedFixtures.AllFields, ExtendedFixtures.Process(10, "app")));
        using var page = new ProcessesPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        page.ShowProcess(10);
        await WaitFor(() => page.CanBlockInFirewall);

        page.RequestBlockCommand.Execute(FirewallDirection.Outbound);
        Assert.True(page.IsConfirming);
        Assert.Equal("Block", page.ConfirmButtonText);
        Assert.Contains("C:\\Apps\\app.exe", page.ConfirmText, StringComparison.Ordinal);
        Assert.Contains("Windows Defender Firewall", page.ConfirmText, StringComparison.Ordinal);
        Assert.Empty(session.Blocked);

        page.ConfirmActionCommand.Execute(null);
        await page.FirewallTask!;

        Assert.Equal([("C:\\Apps\\app.exe", FirewallDirection.Outbound)], session.Blocked);
        Assert.False(page.ActionFailed);
        Assert.StartsWith("Blocked outgoing connections of app", page.ActionMessage, StringComparison.Ordinal);
        Assert.False(page.IsBlocking);
    }

    [Fact]
    public async Task A_refused_firewall_change_shows_the_reason()
    {
        var options = new PageFakeOptions
        {
            Firewall = new FirewallInfo("nftables", true, true, false, []),
            FirewallFailure = "Access is denied.",
        };
        using var session = new PageFakeSession(options);
        session.Publish(ExtendedFixtures.Snapshot(ExtendedFixtures.AllFields, ExtendedFixtures.Process(10, "app")));
        using var page = new ProcessesPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        page.ShowProcess(10);
        await WaitFor(() => page.CanBlockInFirewall);

        page.RequestBlockCommand.Execute(FirewallDirection.Inbound);
        page.ConfirmActionCommand.Execute(null);
        await page.FirewallTask!;

        Assert.True(page.ActionFailed);
        Assert.Equal("Access is denied.", page.ActionMessage);
        Assert.Equal(FirewallDirection.Inbound, Assert.Single(session.Blocked).Direction);
    }

    [Theory]
    [InlineData(false, true)]  // no firewall access at all
    [InlineData(true, false)]  // the firewall can be read but not changed from here
    public async Task Block_in_firewall_is_hidden_when_it_cannot_work(bool hasFirewall, bool canModify)
    {
        var options = new PageFakeOptions
        {
            Firewall = hasFirewall ? new FirewallInfo("ufw", true, canModify, false, []) : null,
        };
        using var session = new PageFakeSession(options);
        session.Publish(ExtendedFixtures.Snapshot(ExtendedFixtures.AllFields, ExtendedFixtures.Process(10, "app")));
        using var page = new ProcessesPageViewModel(session, TestData.Inline);
        page.SetActive(true);
        page.ShowProcess(10);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.False(page.CanBlockInFirewall);
        page.RequestBlockCommand.Execute(FirewallDirection.Outbound);
        Assert.False(page.IsConfirming);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }
}

/// <summary>The extended columns in the real window; every test saves a screenshot.</summary>
public sealed class ProcessesExtendedColumnsViewTests
{
    private static PageWindow Open(string[] columns, bool grouped, ProcessSnapshot snapshot, PageFakeOptions? extra = null,
        double height = 900)
    {
        var settings = new HelmSettings();
        settings.Display.ProcessColumns = [.. columns];
        settings.Display.GroupProcesses = grouped;
        var session = new PageFakeSession(new PageFakeOptions
        {
            Settings = settings,
            ProcessControl = extra?.ProcessControl,
            Firewall = extra?.Firewall,
        });
        session.Publish(snapshot);
        return new PageWindow(session, "processes", height: height);
    }

    [AvaloniaFact]
    public void Processes_many_columns()
    {
        using var window = Open(ProcessTablePerformanceTests.ManyColumns, grouped: false,
            ExtendedFixtures.Demo(ExtendedFixtures.Time));
        var page = window.Page<ProcessesPageViewModel>();
        Assert.Equal(15, page.Table.Layout.Columns.Count);

        var headers = window.Find<ProcessHeaderPanel>("HeaderColumns");
        Assert.Equal(page.Table.Layout.Columns,
            headers.Children.Where(c => c.IsVisible).OrderBy(c => c.Bounds.X).Select(ProcessColumnsPanel.GetColumn));

        // Every visible row draws every column but the name, with the row's texts.
        var list = window.Find<ListBox>("RowList");
        var panels = list.GetVisualDescendants().OfType<ProcessRowPanel>().ToList();
        Assert.InRange(panels.Count, 10, 40);
        foreach (var panel in panels)
        {
            Assert.Equal(page.Table.Layout.Columns.Skip(1), panel.DrawnColumns);
            Assert.Equal(panel.Row!.CellText(ProcessColumn.Network), panel.CellText(ProcessColumn.Network));
        }

        Assert.Contains(panels, p => p.CellText(ProcessColumn.Network) != SensorFormatter.NotAvailable &&
            p.CellText(ProcessColumn.Network) != "0 bit/s");
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_too_many_columns_scroll_sideways_with_the_header()
    {
        string[] all = [.. ProcessColumns.All.Select(ProcessColumns.Key)];
        using var window = Open(all, grouped: false, ExtendedFixtures.Demo(ExtendedFixtures.Time));
        var list = window.Find<ListBox>("RowList");
        var rows = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.True(rows.Extent.Width > rows.Viewport.Width + 1000,
            $"extent {rows.Extent.Width}, viewport {rows.Viewport.Width}");

        rows.Offset = new Avalonia.Vector(1200, 0);
        PageWindow.Pump();

        Assert.Equal(1200, window.Find<ScrollViewer>("HeaderScroll").Offset.X);
        var header = window.Find<Button>("GpuHeader");
        var cell = list.GetVisualDescendants().OfType<ProcessRowPanel>().First();
        var headerX = header.TranslatePoint(default, window.Window)!.Value.X;
        var cellX = cell.TranslatePoint(default, window.Window)!.Value.X + cell.ColumnLeft(ProcessColumn.Gpu);
        Assert.Equal(headerX, cellX, 0.5);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Right_and_left_expand_and_collapse_even_when_the_list_scrolls_sideways()
    {
        string[] all = [.. ProcessColumns.All.Select(ProcessColumns.Key)];
        using var window = Open(all, grouped: true, ExtendedFixtures.Demo(ExtendedFixtures.Time));
        var page = window.Page<ProcessesPageViewModel>();
        var list = window.Find<ListBox>("RowList");
        var rows = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.True(rows.Extent.Width > rows.Viewport.Width);
        var firefox = page.Table.Rows.Single(r => r.Name == "Firefox" && r.IsGroup);
        page.Table.SelectedRow = firefox;
        PageWindow.Pump();
        list.ContainerFromItem(firefox)!.Focus();

        Avalonia.Headless.HeadlessWindowExtensions.KeyPress(window.Window, Avalonia.Input.Key.Right,
            Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.ArrowRight, null);
        PageWindow.Pump();
        Assert.True(firefox.IsExpanded);
        Assert.Equal(0, rows.Offset.X);

        Avalonia.Headless.HeadlessWindowExtensions.KeyPress(window.Window, Avalonia.Input.Key.Left,
            Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.ArrowLeft, null);
        PageWindow.Pump();
        Assert.False(page.Table.Rows.Single(r => r.Name == "Firefox" && r.IsGroup).IsExpanded);
    }

    [AvaloniaFact]
    public void Processes_memory_trend_arrows()
    {
        var series = ExtendedFixtures.Series(5, ExtendedFixtures.AllFields,
            ExtendedFixtures.Process(1, "leaky-service", cpu: 4, privateMiB: 900, privateDeltaMiB: 0.2),
            ExtendedFixtures.Process(2, "browser", cpu: 3, privateMiB: 1400, privateDeltaMiB: 6),
            ExtendedFixtures.Process(3, "compiler", cpu: 2.5, privateMiB: 700, privateDeltaMiB: -40),
            ExtendedFixtures.Process(4, "editor", cpu: 2, privateMiB: 300, privateDeltaMiB: 0.02),
            ExtendedFixtures.Process(5, "shell", cpu: 1, privateMiB: 40, privateDeltaMiB: 0),
            ExtendedFixtures.Process(6, "indexer", cpu: 0.5, privateMiB: 250, privateDeltaMiB: -2)).ToList();
        using var window = Open(["name", "pid", "cpu", "memory", "memory-trend", "working-set-delta", "working-set",
            "peak-working-set"], grouped: false, series[0]);
        foreach (var snapshot in series.Skip(1))
        {
            // The last list also has a process seen for the first time: "new", no arrow.
            window.Session.Publish(snapshot == series[^1]
                ? new ProcessSnapshot(snapshot.Time, snapshot.Fields, [.. snapshot.Processes,
                    new ProcessInfo(7, 1, 1, "just-started", null, "flo", "just-started", double.NaN, 1_000_000,
                        1_000_000, 1, 1, double.NaN, double.NaN)])
                : snapshot);
            PageWindow.Pump();
        }

        var page = window.Page<ProcessesPageViewModel>();
        // 0.2 MiB per 2 s (100 KiB/s): a slow leak that one sample's change never showed.
        Assert.Equal(ProcessTrend.Up, page.Table.Rows.Single(r => r.Name == "leaky-service").MemoryTrend);
        Assert.Equal(ProcessTrend.Down, page.Table.Rows.Single(r => r.Name == "compiler").MemoryTrend);
        Assert.Equal(ProcessTrend.Flat, page.Table.Rows.Single(r => r.Name == "editor").MemoryTrend);
        Assert.Equal(ProcessTrend.New, page.Table.Rows.Single(r => r.Name == "just-started").MemoryTrend);

        // The tooltip of the trend cell gives the rate in MiB per minute.
        var panel = window.All<ProcessRowPanel>().Single(p => p.Row?.Name == "leaky-service");
        panel.PointAt(ProcessColumn.MemoryTrend);
        Assert.Equal("Growing: private memory +6.0 MiB/min over the last 8.0 s (5 samples).", panel.CurrentToolTip);

        // Assistive technology reads the drawn cells through the row's automation peer.
        var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(panel);
        Assert.Equal("leaky-service, PID 1, CPU 4.0 %, Memory (private) 900.8 MiB, Memory trend +6.0 MiB/min, " +
            "Working set delta +204.8 KiB, Working set 1.1 GiB, Peak working set 400.0 MiB", peer.GetName());
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_grouped_sums()
    {
        using var window = Open(["name", "cpu", "cpu-time", "memory", "peak-working-set", "threads", "gpu",
                "gpu-engine", "user", "status"], grouped: true, ExtendedFixtures.Demo(ExtendedFixtures.Time));
        var page = window.Page<ProcessesPageViewModel>();
        var firefox = page.Table.Rows.Single(r => r.Name == "Firefox" && r.IsGroup);
        page.Table.ToggleExpand(firefox);
        PageWindow.Pump();

        Assert.Equal(12, firefox.Count);
        Assert.Equal(SensorFormatter.NotAvailable, firefox.CellText(ProcessColumn.PeakWorkingSet));
        Assert.Equal(SensorFormatter.NotAvailable, firefox.CellText(ProcessColumn.GpuEngine));
        Assert.Equal("demo", firefox.CellText(ProcessColumn.User));
        var members = page.Table.Rows.Where(r => r.Name == "Firefox" && !r.IsGroup).ToList();
        Assert.Equal(firefox.Value(ProcessColumn.Threads), members.Sum(m => m.Value(ProcessColumn.Threads)));
        Assert.All(members, m => Assert.NotEqual(SensorFormatter.NotAvailable, m.CellText(ProcessColumn.PeakWorkingSet)));
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_details_drawer_extended()
    {
        using var window = Open(["name", "pid", "cpu", "memory", "memory-trend"], grouped: false,
            ExtendedFixtures.Demo(ExtendedFixtures.Time), new PageFakeOptions
            {
                ProcessControl = new ProcessesFakeControl(),
                Firewall = new FirewallInfo("Windows Defender Firewall", true, true, false, []),
            }, height: 1500);
        var page = window.Page<ProcessesPageViewModel>();

        Assert.True(page.ShowProcess(27416)); // Unity Editor's main process
        for (var i = 0; i < 100 && !page.CanBlockInFirewall; i++)
        {
            Thread.Sleep(10);
            PageWindow.Pump();
        }

        PageWindow.Pump();
        Assert.True(window.Find<Button>("BlockButton").IsVisible);
        Assert.Equal("/opt/unity/Editor/Unity -projectPath /home/demo/projects/helm-game",
            window.Find<SelectableTextBlock>("CommandLineText").Text);
        Assert.True(window.Find<Button>("CopyCommandLineButton").IsVisible);
        var facts = window.Find<ItemsControl>("FactSections").GetVisualDescendants().OfType<TextBlock>()
            .Select(t => t.Text).ToList();
        Assert.Contains("PEAK WORKING SET", facts);
        Assert.Contains("Unity Editor", facts); // description
        Assert.Contains("x64", facts);
        Screenshots.Save(window.Window);
    }

    [AvaloniaFact]
    public void Processes_column_chooser_sections()
    {
        using var window = Open(["name", "pid", "cpu", "memory"], grouped: true,
            ExtendedFixtures.Demo(ExtendedFixtures.Time));
        window.Click(window.Find<Button>("ColumnsButton"));
        PageWindow.Pump();

        // The flyout lives in the window's overlay layer (headless: overlay popups).
        Visual overlay = window.Window.GetVisualDescendants().OfType<CheckBox>().Any()
            ? window.Window
            : Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(window.Window)!;
        var micro = overlay.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("USAGE", micro);
        Assert.Contains("ADVANCED", micro);
        Assert.Equal(2, overlay.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == "SLOW" && t.IsEffectivelyVisible));
        var boxes = overlay.GetVisualDescendants().OfType<CheckBox>().ToList();
        Assert.Equal(ProcessColumns.Count - 1, boxes.Count);
        Assert.True(boxes.All(b => b.Bounds.Width > 0));
        Screenshots.Save(window.Window);
    }
}
