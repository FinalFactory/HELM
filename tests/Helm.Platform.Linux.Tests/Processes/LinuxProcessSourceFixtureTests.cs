using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Tests.Processes;

/// <summary>
/// The process source against the captured container tree. Runs on every OS: on Linux the directory is listed with
/// readdir and files opened with openat (the production path), elsewhere with the portable fallback.
/// </summary>
public sealed class LinuxProcessSourceFixtureTests
{
    private const ProcessFields ExpectedFields = ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.IoBytes | ProcessFields.IoOperations | ProcessFields.PageFaults | ProcessFields.CommitBytes |
        ProcessFields.BasePriority | ProcessFields.SessionId | ProcessFields.Status | ProcessFields.PeakWorkingSet;

    /// <summary>Both I/O fields come from the io file and are missing together.</summary>
    private const ProcessFields Io = ProcessFields.IoBytes | ProcessFields.IoOperations;

    /// <summary>Peak working set is an expensive field, off by default: missing, never 0.</summary>
    private const ProcessFields PeakOff = ProcessFields.PeakWorkingSet;

    [Fact]
    public void Extended_counters_come_from_stat_and_io()
    {
        using var source = Create(ProcessFixture.Captured());
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        // 1 (bash) S ppid 0, pgrp 1, session 1, … minflt 1403, cminflt 2360, majflt 0 … nice 0 … vsize 4435968.
        var init = processes.Single(p => p.ProcessId == 1);
        Assert.Equal(1403UL, init.PageFaults);
        Assert.Equal(4435968UL, init.CommitBytes);
        Assert.Equal(0, init.BasePriority);
        Assert.Equal(1, init.SessionId);
        Assert.Equal(ProcessStatus.Running, init.Status);
        Assert.Equal(313UL, init.IoReadOperations); // syscr
        Assert.Equal(22UL, init.IoWriteOperations); // syscw
        Assert.Equal(0UL, init.IoOtherOperations);

        Assert.Equal(ProcessStatus.Zombie, processes.Single(p => p.ProcessId == 15).Status);
        Assert.Equal(ProcessStatus.Running, processes.Single(p => p.ProcessId == 12).Status);
        Assert.Equal(PeakOff, init.Missing);
        Assert.Equal(0UL, init.PeakWorkingSetBytes);
    }

    [Fact]
    public void Handle_counts_are_an_expensive_field_where_descriptor_counts_exist()
    {
        // The captured tree has no fd directories: no counts, so no handle counts at all.
        using (var captured = Create(ProcessFixture.Captured(), allowNative: false))
        {
            Assert.Equal(ProcessFields.None, captured.SupportedFields & ProcessFields.HandleCount);
            Assert.Equal(ProcessFields.PeakWorkingSet, captured.ExpensiveFields);
        }

        using var tree = ProcessFixture.CopyOfCaptured();
        foreach (var descriptor in (ReadOnlySpan<int>)[0, 1, 2, 5])
        {
            tree.Write($"proc/1/fd/{descriptor}", "/dev/null");
        }

        Directory.CreateDirectory(tree.PathOf("proc/15/fd")); // A zombie: empty table.
        using var source = Create(tree.Options, allowNative: false);
        var processes = new List<ProcessCounters>();
        Assert.Equal(ProcessFields.HandleCount, source.SupportedFields & ProcessFields.HandleCount);
        Assert.Equal(ProcessFields.PeakWorkingSet | ProcessFields.HandleCount, source.ExpensiveFields);

        Assert.True(source.Read(processes));
        Assert.Equal(ProcessFields.HandleCount, processes.Single(p => p.ProcessId == 1).Missing & ProcessFields.HandleCount);

        source.EnabledExpensiveFields = ProcessFields.HandleCount;
        Assert.True(source.Read(processes));
        var init = processes.Single(p => p.ProcessId == 1);
        Assert.Equal(4, init.HandleCount);
        Assert.Equal(ProcessFields.PeakWorkingSet, init.Missing);
        // Empty or missing tables are unknown, not 0.
        Assert.Equal(ProcessFields.HandleCount, processes.Single(p => p.ProcessId == 15).Missing & ProcessFields.HandleCount);
        Assert.Equal(ProcessFields.HandleCount, processes.Single(p => p.ProcessId == 8).Missing & ProcessFields.HandleCount);
    }

    [Theory]
    [InlineData("T", ProcessStatus.Suspended)]
    [InlineData("t", ProcessStatus.Suspended)]
    [InlineData("D", ProcessStatus.Running)]
    [InlineData("R", ProcessStatus.Running)]
    [InlineData("I", ProcessStatus.Running)]
    public void Stopped_processes_are_suspended(string state, ProcessStatus expected)
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/12/stat", File.ReadAllText(tree.PathOf("proc/12/stat"))
            .Replace("12 (sleep) S ", $"12 (sleep) {state} ", StringComparison.Ordinal)
            .Replace(" 20 0 1 0 5581241 ", " 39 19 1 0 5581241 ", StringComparison.Ordinal));
        using var source = Create(tree.Options);
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        var process = processes.Single(p => p.ProcessId == 12);
        Assert.Equal(expected, process.Status);
        Assert.Equal(19, process.BasePriority);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Peak_working_set_is_read_from_status_only_while_enabled(bool allowNative)
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        var source = Create(tree.Options, allowNative: allowNative);
        var processes = new List<ProcessCounters>();
        Assert.Equal(ProcessFields.PeakWorkingSet, source.ExpensiveFields);
        Assert.Equal(ProcessFields.None, source.EnabledExpensiveFields);
        Assert.True(source.Read(processes));
        Assert.Equal(17, source.OpenHandleCount);

        // Only expensive fields can be enabled.
        source.EnabledExpensiveFields = ProcessFields.PeakWorkingSet | ProcessFields.GuiObjects;
        Assert.Equal(ProcessFields.PeakWorkingSet, source.EnabledExpensiveFields);
        Assert.True(source.Read(processes));

        // VmHWM: 3484 kB for bash; the zombie (15) has none: missing, not 0.
        var init = processes.Single(p => p.ProcessId == 1);
        Assert.Equal(3484UL * 1024, init.PeakWorkingSetBytes);
        Assert.Equal(ProcessFields.None, init.Missing);
        Assert.Equal(1556UL * 1024, processes.Single(p => p.ProcessId == 11).PeakWorkingSetBytes);
        var zombie = processes.Single(p => p.ProcessId == 15);
        Assert.Equal(ProcessFields.PeakWorkingSet, zombie.Missing & ProcessFields.PeakWorkingSet);
        // One more kept-open file per process (all six have a status file).
        Assert.Equal(23, source.OpenHandleCount);

        // Switched off again: the status descriptors are given back.
        source.EnabledExpensiveFields = ProcessFields.None;
        Assert.True(source.Read(processes));
        Assert.Equal(17, source.OpenHandleCount);
        Assert.Equal(PeakOff, processes.Single(p => p.ProcessId == 1).Missing);
        source.Dispose();
        Assert.Equal(0, source.OpenHandleCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Captured_tree_lists_every_process_with_exact_counters(bool allowNative)
    {
        using var source = Create(ProcessFixture.Captured(), allowNative: allowNative);
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        Assert.Equal(ExpectedFields, source.SupportedFields);
        Assert.Equal([1, 8, 10, 11, 12, 15], processes.Select(p => p.ProcessId).Order());

        // 1 (bash) S 0 … utime 1 stime 1 … threads 1 … starttime 5581230; statm 1083 871 804 …
        var init = processes.Single(p => p.ProcessId == 1);
        Assert.Equal(0, init.ParentProcessId);
        Assert.Equal(ProcessFixture.StartTicks(5581230), init.StartTimeTicks);
        Assert.Equal(2UL * 100_000, init.CpuTimeTicks);
        Assert.Equal(1, init.ThreadCount);
        Assert.Equal(871UL * 4096, init.WorkingSetBytes);
        Assert.Equal((871UL - 804) * 4096, init.PrivateBytes);
        Assert.Equal(4926UL, init.IoReadBytes);
        Assert.Equal(1486848UL, init.IoWriteBytes);
        Assert.Equal(0, init.HandleCount);

        var weird = processes.Single(p => p.ProcessId == 8);
        Assert.Equal(1, weird.ParentProcessId);
        Assert.Equal(ProcessFixture.StartTicks(5581240), weird.StartTimeTicks);
        Assert.Equal(421UL * 4096, weird.WorkingSetBytes);

        // Its io was denied: reported as 0, the process itself is still listed with everything else.
        var nobody = processes.Single(p => p.ProcessId == 11);
        Assert.Equal(0UL, nobody.IoReadBytes);
        Assert.Equal(0UL, nobody.IoWriteBytes);
        Assert.Equal(Io | PeakOff, nobody.Missing);
        Assert.Equal(389UL * 4096, nobody.WorkingSetBytes);

        var zombie = processes.Single(p => p.ProcessId == 15);
        Assert.Equal(12, zombie.ParentProcessId);
        Assert.Equal(0UL, zombie.WorkingSetBytes);
        Assert.Equal(0UL, zombie.PrivateBytes);
    }

    [Fact]
    public void Start_time_is_boot_time_plus_clock_ticks()
    {
        var expected = new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero);
        var clock = new ProcClock(expected.ToUnixTimeSeconds(), 100, 4096);

        Assert.Equal(expected.UtcTicks + TimeSpan.FromSeconds(12.34).Ticks, clock.ToStartTimeTicks(1234));
        Assert.Equal((ulong)TimeSpan.FromSeconds(1.5).Ticks, clock.ToTimeSpanTicks(150));

        // A clock rate that does not divide 10^7 must not lose precision.
        var odd = new ProcClock(expected.ToUnixTimeSeconds(), 1024, 4096);
        Assert.Equal((ulong)TimeSpan.TicksPerSecond * 3, odd.ToTimeSpanTicks(3072));
    }

    [Fact]
    public void Details_give_name_command_line_and_user()
    {
        using var source = Create(ProcessFixture.Captured());

        Assert.True(source.TryGetDetails(8, ProcessFixture.StartTicks(5581240), out var weird));
        Assert.Equal("my (weird) proc", weird.Name);
        Assert.Equal("/tmp/my (weird) proc 600", weird.CommandLine);
        Assert.Equal("root", weird.UserName);
        // The fixture cannot hold the exe symlink: unreadable links are null, never guessed.
        Assert.Null(weird.ExecutablePath);

        // comm is cut to "a-very-long-pro"; argv[0] completes it.
        Assert.True(source.TryGetDetails(10, ProcessFixture.StartTicks(5581240), out var longName));
        Assert.Equal("a-very-long-process-name", longName.Name);
        Assert.Equal("/tmp/a-very-long-process-name -c sleep 600; true two words", longName.CommandLine);

        Assert.True(source.TryGetDetails(11, ProcessFixture.StartTicks(5581240), out var nobody));
        Assert.Equal("nobody", nobody.UserName);

        Assert.True(source.TryGetDetails(15, ProcessFixture.StartTicks(5581241), out var zombie));
        Assert.Equal("sleep", zombie.Name);
        Assert.Null(zombie.CommandLine);
    }

    [Fact]
    public void Details_give_the_login_user_and_the_systemd_unit()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        // Run as nobody, but started from root's login session (su/sudo keep the login uid).
        tree.Write("proc/11/loginuid", "0");
        tree.Write("proc/11/cgroup", "0::/user.slice/user-0.slice/session-3.scope\n");
        tree.Write("proc/8/loginuid", "4294967295");
        tree.Write("proc/8/cgroup", "0::/system.slice/weird.service\n");
        using var source = Create(tree.Options);

        Assert.True(source.TryGetDetails(11, ProcessFixture.StartTicks(5581240), out var nobody));
        Assert.Equal("nobody", nobody.UserName);
        Assert.Equal("root", nobody.SessionUserName);
        Assert.Equal("session-3.scope", nobody.Services);

        Assert.True(source.TryGetDetails(8, ProcessFixture.StartTicks(5581240), out var daemon));
        Assert.Null(daemon.SessionUserName);
        Assert.Equal("weird.service", daemon.Services);

        // No audit login uid and no cgroup file (old or stripped kernels): unknown, not guessed.
        Assert.True(source.TryGetDetails(10, ProcessFixture.StartTicks(5581240), out var bare));
        Assert.Null(bare.SessionUserName);
        Assert.Null(bare.Services);
    }

    [Fact]
    public void Details_refuse_a_wrong_start_time_or_a_missing_process()
    {
        using var source = Create(ProcessFixture.Captured());

        Assert.False(source.TryGetDetails(8, ProcessFixture.StartTicks(5581241), out _));
        Assert.False(source.TryGetDetails(4242, ProcessFixture.StartTicks(5581240), out _));
        Assert.False(source.TryGetDetails(0, 0, out _));
        Assert.False(source.TryGetDetails(-1, 0, out _));
    }

    [Fact]
    public void Unknown_uid_is_shown_as_its_number_and_a_new_passwd_entry_is_picked_up()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/11/status", File.ReadAllText(tree.PathOf("proc/11/status"))
            .Replace("Uid:\t65534\t65534", "Uid:\t1234\t1234", StringComparison.Ordinal));
        using var source = Create(tree.Options);

        Assert.True(source.TryGetDetails(11, ProcessFixture.StartTicks(5581240), out var before));
        Assert.Equal("1234", before.UserName);

        File.AppendAllText(tree.PathOf("etc/passwd"), "alice:x:1234:1234::/home/alice:/bin/sh\n");
        File.SetLastWriteTimeUtc(tree.PathOf("etc/passwd"), DateTime.UtcNow.AddMinutes(1));
        Assert.True(source.TryGetDetails(11, ProcessFixture.StartTicks(5581240), out var after));
        Assert.Equal("alice", after.UserName);
    }

    [Fact]
    public void Listed_process_without_files_is_skipped_and_non_process_entries_are_ignored()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        Directory.CreateDirectory(tree.PathOf("proc/99")); // Exited between readdir and open.
        Directory.CreateDirectory(tree.PathOf("proc/self"));
        Directory.CreateDirectory(tree.PathOf("proc/net"));
        tree.Write("proc/12345", "a file, not a process directory");
        using var source = Create(tree.Options);
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        Assert.Equal([1, 8, 10, 11, 12, 15], processes.Select(p => p.ProcessId).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dispose_releases_every_descriptor_and_a_new_tree_state_is_read_fresh(bool allowNative)
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        var processes = new List<ProcessCounters>();
        var source = Create(tree.Options, allowNative: allowNative);
        Assert.True(source.Read(processes));
        Assert.Equal(6, source.TrackedProcessCount);
        // Three files for each of 6 processes, minus the io of 11 (missing).
        Assert.Equal(17, source.OpenHandleCount);
        source.Dispose();
        Assert.Equal(0, source.OpenHandleCount);

        // Windows cannot delete open files, so the tree changes only after the source let go of them.
        var stat12 = File.ReadAllText(tree.PathOf("proc/12/stat"));
        tree.DeleteProcess(15);
        tree.DeleteProcess(12);
        tree.Write("proc/500/stat", stat12.Replace("12 (sleep)", "500 (sleep)", StringComparison.Ordinal));
        tree.Write("proc/500/statm", "676 414 391 4 0 89 0\n");

        using var reopened = Create(tree.Options, allowNative: allowNative);
        Assert.True(reopened.Read(processes));
        Assert.Equal([1, 8, 10, 11, 500], processes.Select(p => p.ProcessId).Order());
        // 1, 8, 10: three files each; 11 and 500 have no io file.
        Assert.Equal(13, reopened.OpenHandleCount);
    }

    [Fact]
    public void Process_that_exits_between_reads_is_dropped_with_its_descriptors()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows cannot delete a directory whose files are open; this path is covered on Linux.
            return;
        }

        using var tree = ProcessFixture.CopyOfCaptured();
        using var source = Create(tree.Options);
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var before = source.OpenHandleCount;

        tree.DeleteProcess(10);
        Assert.True(source.Read(processes));

        // Unlinked fixture files stay readable through open descriptors (unlike procfs, where reads then fail with
        // ESRCH), so the process is gone only from the listing: that alone must drop it.
        Assert.DoesNotContain(processes, p => p.ProcessId == 10);
        Assert.Equal(5, source.TrackedProcessCount);
        Assert.Equal(before - 3, source.OpenHandleCount);
    }

    [Fact]
    public void Reused_pid_read_without_kept_files_gets_the_new_start_time()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        // Budget 0: every file is opened, read and closed per tick (what happens beyond the descriptor budget).
        using var source = Create(tree.Options, handleBudget: 0);
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        Assert.Equal(0, source.OpenHandleCount);
        Assert.Equal(ProcessFixture.StartTicks(5581240), processes.Single(p => p.ProcessId == 8).StartTimeTicks);

        tree.Write("proc/8/stat", File.ReadAllText(tree.PathOf("proc/8/stat"))
            .Replace(" 5581240 ", " 6000000 ", StringComparison.Ordinal));
        Assert.True(source.Read(processes));

        Assert.Equal(ProcessFixture.StartTicks(6000000), processes.Single(p => p.ProcessId == 8).StartTimeTicks);
        Assert.Equal(0, source.OpenHandleCount);
    }

    [Fact]
    public void Io_or_statm_that_fails_for_one_tick_is_missing_not_zero_and_comes_back()
    {
        // Regression: an io read that failed with anything but "denied" (EMFILE, ENOENT, …) reported 0 bytes without
        // the Missing flag; the tracker stored 0 as the previous value and the next good read showed the process's
        // lifetime I/O as one interval's rate. A failed statm read reported 0 private bytes the same way.
        using var tree = ProcessFixture.CopyOfCaptured();
        // Budget 0: open-read-close every tick, the path used beyond the descriptor budget.
        using var source = Create(tree.Options, handleBudget: 0);
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        Assert.Equal(PeakOff, processes.Single(p => p.ProcessId == 1).Missing);

        var io = File.ReadAllText(tree.PathOf("proc/1/io"));
        var statm = File.ReadAllText(tree.PathOf("proc/1/statm"));
        File.Delete(tree.PathOf("proc/1/io"));
        File.Delete(tree.PathOf("proc/1/statm"));
        Assert.True(source.Read(processes));

        var failed = processes.Single(p => p.ProcessId == 1);
        Assert.Equal(Io | ProcessFields.PrivateBytes | PeakOff, failed.Missing);
        // Working set still comes from stat (its rss field: 764 pages; statm said 871 a moment later).
        Assert.Equal(764UL * 4096, failed.WorkingSetBytes);

        tree.Write("proc/1/io", io);
        tree.Write("proc/1/statm", statm);
        Assert.True(source.Read(processes));

        // A transient failure is not a permanent "denied": the next tick reads the files again.
        var back = processes.Single(p => p.ProcessId == 1);
        Assert.Equal(PeakOff, back.Missing);
        Assert.Equal(4926UL, back.IoReadBytes);
        Assert.Equal((871UL - 804) * 4096, back.PrivateBytes);
    }

    [Fact]
    public void Io_that_parses_badly_stays_missing_like_denied_io()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/8/io", "garbage\n");
        using var source = Create(tree.Options);
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));
        Assert.True(source.Read(processes));

        // Unparsable (8) and unreadable (11: its io was denied in the capture, so the fixture has no io file).
        Assert.Equal(Io | PeakOff, processes.Single(p => p.ProcessId == 8).Missing);
        Assert.Equal(Io | PeakOff, processes.Single(p => p.ProcessId == 11).Missing);
        Assert.Equal(PeakOff, processes.Single(p => p.ProcessId == 1).Missing);
    }

    [Fact]
    public void Descriptor_budget_is_never_exceeded_and_all_processes_are_still_read()
    {
        using var source = Create(ProcessFixture.Captured(), handleBudget: 4);
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));
        Assert.True(source.Read(processes));

        Assert.Equal(4, source.OpenHandleCount);
        Assert.Equal(6, processes.Count);
        Assert.Equal(4926UL, processes.Single(p => p.ProcessId == 1).IoReadBytes);
        Assert.Equal(841UL * 4096, processes.Single(p => p.ProcessId == 10).WorkingSetBytes);
    }

    [Fact]
    public void Kernel_without_io_accounting_does_not_claim_io()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        foreach (var io in Directory.EnumerateFiles(tree.PathOf("proc"), "io", SearchOption.AllDirectories))
        {
            File.WriteAllText(io, "rchar: 1\nwchar: 2\nsyscr: 3\nsyscw: 4\n");
        }

        using var source = Create(tree.Options);
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));
        Assert.Equal(ExpectedFields & ~ProcessFields.IoBytes, source.SupportedFields);
        Assert.All(processes, p => Assert.Equal(0UL, p.IoReadBytes));
    }

    [Fact]
    public void Missing_root_or_boot_time_means_no_source()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/stat", "cpu  1 2 3 4\n");

        Assert.Null(LinuxProcessSource.TryCreate(tree.Options));
        Assert.Null(LinuxProcessSource.TryCreate(new LinuxPlatformOptions { ProcRoot = tree.PathOf("nowhere") }));
    }

    [Fact]
    public void Registration_adds_the_process_source()
    {
        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(ProcessFixture.Captured()));

        Assert.True(services.Has<IProcessSource>());
        // Control sends real signals, so it exists only on Linux.
        Assert.Equal(OperatingSystem.IsLinux(), services.Has<IProcessControl>());
        Assert.DoesNotContain(services.Diagnostics, d => d.StartsWith("Process", StringComparison.Ordinal));
    }

    [Fact]
    public void Registration_explains_a_missing_process_source()
    {
        using var tree = ProcessFixture.CopyOfCaptured();
        tree.Write("proc/stat", "cpu  1 2 3 4\n");

        using var services = PlatformBuilder.Build(new SourcesOnlyBackend(tree.Options));

        Assert.False(services.Has<IProcessSource>());
        Assert.False(services.Has<IProcessControl>());
        Assert.Contains(services.Diagnostics, d => d.StartsWith("Processes not available", StringComparison.Ordinal));
    }

    internal static LinuxProcessSource Create(LinuxPlatformOptions options, int handleBudget = 1000,
        bool allowNative = true)
    {
        var source = LinuxProcessSource.TryCreate(options, ProcessFixture.Clock, handleBudget, allowNative);
        Assert.NotNull(source);
        return source;
    }

    private sealed class SourcesOnlyBackend(LinuxPlatformOptions options) : IPlatformBackend
    {
        public string Name => "linux-processes-test";

        public void Configure(PlatformBuilder builder) => LinuxSources.Register(builder, options);
    }
}
