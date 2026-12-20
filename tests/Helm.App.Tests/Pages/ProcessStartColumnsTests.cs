using Helm.App.Formatting;
using Helm.App.ViewModels;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.Tests.Pages;

/// <summary>Running time, start time and parent: when and by whom a process was started.</summary>
public sealed class ProcessStartColumnsTests
{
    private static readonly ProcessColumnLayout StartColumns =
        new([ProcessColumn.RunningTime, ProcessColumn.StartTime, ProcessColumn.Parent, ProcessColumn.CpuTime]);

    private static ProcessTableViewModel Table(ProcessListMode mode, ProcessSnapshot? snapshot = null)
    {
        var table = new ProcessTableViewModel { Mode = mode, Layout = StartColumns };
        table.Update(snapshot ?? ProcessFixtures.Snapshot());
        return table;
    }

    [Fact]
    public void Running_time_is_wall_clock_time_since_the_start()
    {
        var table = Table(ProcessListMode.Flat);

        Assert.Equal("0:00:08", table.Rows.Single(r => r.Name == "htop").CellText(ProcessColumn.RunningTime));
        Assert.Equal("0:12:00", table.Rows.Single(r => r.Name == "dotnet").CellText(ProcessColumn.RunningTime));
        Assert.Equal(12 * 60, table.Rows.Single(r => r.Name == "dotnet").Value(ProcessColumn.RunningTime), 6);

        // From a day on: days, hours and minutes.
        Assert.Equal("2 d 00:00", table.Rows.Single(r => r.Name == "systemd").CellText(ProcessColumn.RunningTime));
    }

    [Theory]
    [InlineData(0, "0:00:00")]
    [InlineData(59.9, "0:00:59")]
    [InlineData(4 * 3600 + 12 * 60 + 5, "4:12:05")]
    [InlineData(24 * 3600 - 1, "23:59:59")]
    [InlineData(24 * 3600, "1 d 00:00")]
    [InlineData(3 * 86400 + 4 * 3600 + 12 * 60 + 59, "3 d 04:12")]
    public void Running_time_format(double seconds, string expected) =>
        Assert.Equal(expected, ProcessColumns.Elapsed(seconds));

    [Fact]
    public void Start_time_is_the_local_moment_with_the_date_when_not_today()
    {
        var table = Table(ProcessListMode.Flat);
        var time = ProcessFixtures.Time;

        var htop = table.Rows.Single(r => r.Name == "htop");
        Assert.Equal(ValueFormatter.FormatMoment(time - TimeSpan.FromSeconds(8), time),
            htop.CellText(ProcessColumn.StartTime));

        // Two days ago always carries a date.
        var systemd = table.Rows.Single(r => r.Name == "systemd").CellText(ProcessColumn.StartTime);
        Assert.Equal(ValueFormatter.FormatMoment(time - TimeSpan.FromDays(2), time), systemd);
        Assert.Contains(" ", systemd, StringComparison.Ordinal);
    }

    [Fact]
    public void Sorting_by_start_time_puts_the_newest_first_and_by_running_time_the_oldest()
    {
        var table = Table(ProcessListMode.Flat);

        table.SortCommand.Execute(ProcessColumn.StartTime);
        Assert.True(table.SortDescending);
        Assert.Equal("htop", table.Rows[0].Name);

        table.SortCommand.Execute(ProcessColumn.RunningTime);
        Assert.True(table.SortDescending);
        // Both started two days ago: equal running times fall back to the pid.
        Assert.Equal(["systemd", "sshd"], table.Rows.Take(2).Select(r => r.Name));
    }

    [Fact]
    public void Parent_is_name_and_pid_exited_or_a_dash()
    {
        var table = Table(ProcessListMode.Flat);
        string Parent(string name) => table.Rows.Single(r => r.Name == name).CellText(ProcessColumn.Parent);

        Assert.Equal("rider · 1300", Parent("dotnet"));
        Assert.Equal("systemd · 1", Parent("sshd"));

        // Pid 2100 belongs to a process that started after orphan-worker: its real parent has exited.
        Assert.Equal("2100 · exited", Parent("orphan-worker"));

        // No parent reported (pid 1's parent is 0).
        Assert.Equal(SensorFormatter.NotAvailable, Parent("systemd"));
    }

    [Fact]
    public void An_application_shows_its_oldest_process()
    {
        var table = Table(ProcessListMode.Grouped);
        var firefox = table.Rows.Single(r => r.Name == "firefox");

        Assert.Equal(3, firefox.Count);
        Assert.Equal("3:00:00", firefox.CellText(ProcessColumn.RunningTime));    // pid 1200, not a sum
        Assert.Equal("plasmashell · 900", firefox.CellText(ProcessColumn.Parent)); // not its own children's parent
    }

    [Fact]
    public void Unknown_start_or_parent_is_a_dash_not_zero()
    {
        var table = Table(ProcessListMode.Flat,
            ProcessFixtures.Snapshot(ProcessFixtures.AllFields & ~(ProcessFields.StartTime | ProcessFields.ParentProcessId)));
        var row = table.Rows.Single(r => r.Name == "dotnet");
        Assert.Equal(SensorFormatter.NotAvailable, row.CellText(ProcessColumn.RunningTime));
        Assert.Equal(SensorFormatter.NotAvailable, row.CellText(ProcessColumn.StartTime));
        Assert.Equal(SensorFormatter.NotAvailable, row.CellText(ProcessColumn.Parent));

        // Supported in general, but 0 for this process: not 1 January 0001.
        var unread = new ProcessInfo(7, 1, 0, "unread", null, null, "unread", 0, 1, 1, 1, 1, 0, 0);
        var single = Table(ProcessListMode.Flat, new ProcessSnapshot(ProcessFixtures.Time, ProcessFixtures.AllFields, [unread]));
        Assert.Equal(SensorFormatter.NotAvailable, single.Rows.Single().CellText(ProcessColumn.RunningTime));
        Assert.Equal(SensorFormatter.NotAvailable, single.Rows.Single().CellText(ProcessColumn.StartTime));
    }

    [Fact]
    public void Session_user_and_services_show_per_process_and_a_dash_when_a_group_differs()
    {
        var start = ProcessFixtures.Time.UtcTicks - TimeSpan.TicksPerHour;
        ProcessInfo Host(int pid, string? services, string? sessionUser) => new(pid, 600, start + pid, "svchost",
            @"C:\Windows\System32\svchost.exe", "SYSTEM", "svchost", 0, 1, 1, 1, 1, 0, 0,
            Extended: new ProcessExtendedInfo { Services = services, SessionUserName = sessionUser });
        var snapshot = new ProcessSnapshot(ProcessFixtures.Time, ProcessFixtures.AllFields,
        [
            Host(1001, "Dnscache, nsi", "flo"),
            Host(1002, "BITS", "flo"),
            Host(1003, null, null),
            new ProcessInfo(1004, 1, start, "old", null, null, "old", 0, 1, 1, 1, 1, 0, 0),
        ]);
        var layout = new ProcessColumnLayout([ProcessColumn.SessionUser, ProcessColumn.Service]);
        var flat = new ProcessTableViewModel { Mode = ProcessListMode.Flat, Layout = layout };
        flat.Update(snapshot);
        ProcessRowViewModel Row(int pid) => flat.Rows.Single(r => r.ProcessId == pid);

        Assert.Equal("Dnscache, nsi", Row(1001).CellText(ProcessColumn.Service));
        Assert.Equal("flo", Row(1001).CellText(ProcessColumn.SessionUser));
        Assert.Equal("BITS", Row(1002).CellText(ProcessColumn.Service));

        // Hosts nothing and belongs to no session (a service), or no extended values were read: a dash, never "".
        Assert.Equal(SensorFormatter.NotAvailable, Row(1003).CellText(ProcessColumn.Service));
        Assert.Equal(SensorFormatter.NotAvailable, Row(1003).CellText(ProcessColumn.SessionUser));
        Assert.Equal(SensorFormatter.NotAvailable, Row(1004).CellText(ProcessColumn.Service));

        // Two of the three hosts share the session user but not the services.
        var grouped = new ProcessTableViewModel { Mode = ProcessListMode.Grouped, Layout = layout };
        grouped.Update(new ProcessSnapshot(ProcessFixtures.Time, ProcessFixtures.AllFields,
            [.. snapshot.Processes.Take(2)]));
        var group = grouped.Rows.Single(r => r.Name == "svchost");
        Assert.Equal("flo", group.CellText(ProcessColumn.SessionUser));
        Assert.Equal(SensorFormatter.NotAvailable, group.CellText(ProcessColumn.Service));
    }

    [Fact]
    public void Running_time_advances_with_each_sample()
    {
        var table = Table(ProcessListMode.Flat);
        var row = table.Rows.Single(r => r.Name == "htop");

        table.Update(new ProcessSnapshot(ProcessFixtures.Time + TimeSpan.FromSeconds(2), ProcessFixtures.AllFields,
            ProcessFixtures.Processes()));

        Assert.Same(row, table.Rows.Single(r => r.Name == "htop"));
        Assert.True(row.HasChanged(ProcessColumn.RunningTime));
        Assert.False(row.HasChanged(ProcessColumn.StartTime));
        Assert.Equal("0:00:10", row.CellText(ProcessColumn.RunningTime));
    }
}
