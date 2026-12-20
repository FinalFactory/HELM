using System.Diagnostics.CodeAnalysis;
using Helm.Core.Processes;
using Helm.Core.Tests.Fakes;
using Xunit.Abstractions;

namespace Helm.Core.Tests.Processes;

public sealed class ProcessTrackerTests(ITestOutputHelper output)
{
    private const long Second = TimeSpan.TicksPerSecond;

    private readonly FakeTimeProvider _time = new();
    private readonly FakeProcessSource _source = new();

    [Fact]
    public void First_read_has_details_and_no_rates()
    {
        _source.Add(100, 5_000, "app.exe", @"C:\Apps\app.exe", "alice", cpuTicks: 3 * Second, ioRead: 10,
            threads: 7);
        using var tracker = Create();
        var updates = 0;
        tracker.Updated += () => updates++;

        Tick(tracker);

        Assert.Equal(1, updates);
        var snapshot = tracker.Latest;
        Assert.Equal(FakeTimeProvider.Epoch, snapshot.Time);
        Assert.Equal(FakeProcessSource.AllFields, snapshot.Fields);
        Assert.Equal(7, snapshot.ThreadCount);
        var process = Assert.Single(snapshot.Processes);
        Assert.Equal(100, process.ProcessId);
        Assert.Equal(1, process.ParentProcessId);
        Assert.Equal(5_000, process.StartTimeTicks);
        Assert.Equal("app.exe", process.Name);
        Assert.Equal(@"C:\Apps\app.exe", process.ExecutablePath);
        Assert.Equal("alice", process.UserName);
        Assert.Equal(4096UL, process.WorkingSetBytes);
        Assert.Equal(2048UL, process.PrivateBytes);
        Assert.Equal(10, process.HandleCount);
        Assert.True(double.IsNaN(process.CpuPercent));
        Assert.True(double.IsNaN(process.IoReadRate));
        Assert.True(double.IsNaN(process.IoWriteRate));
    }

    [Fact]
    public void Command_line_comes_from_the_details_and_empty_means_unknown()
    {
        _source.Add(100, 1, "app.exe", "/opt/app");
        _source.Details[(100, 1)] = new ProcessDetails("app.exe", "/opt/app", "/opt/app --flag \"a b\"", null);
        _source.Add(200, 1, "other");
        _source.Details[(200, 1)] = new ProcessDetails("other", null, "", null);
        using var tracker = Create();

        Tick(tracker);

        Assert.Equal("/opt/app --flag \"a b\"", Find(tracker, 100).CommandLine);
        Assert.Null(Find(tracker, 200).CommandLine);
    }

    [Fact]
    public void Cpu_share_is_cpu_time_over_elapsed_times_logical_processors()
    {
        var busy = _source.Add(100, 1, "busy");
        var idle = _source.Add(200, 1, "idle");
        using var tracker = Create(logicalProcessors: 4);
        tracker.Interval = TimeSpan.FromSeconds(2);
        Tick(tracker);

        // 2 s elapsed on 4 processors = 8 s of processor time; 3 s used = 37.5 %.
        _source.Update(busy, c => c with { CpuTimeTicks = c.CpuTimeTicks + (3 * Second) });
        _time.AdvanceSeconds(2);
        Tick(tracker);

        Assert.Equal(37.5, Find(tracker, 100).CpuPercent);
        Assert.Equal(0, Find(tracker, 200).CpuPercent);
        Assert.Equal(1, idle);
    }

    [Fact]
    public void Cpu_share_math_handles_edges()
    {
        Assert.Equal(25, Helm.Core.Sensors.Standard.CpuMath.ProcessShare(0, (ulong)Second, TimeSpan.FromSeconds(1), 4));
        Assert.Equal(100, Helm.Core.Sensors.Standard.CpuMath.ProcessShare(0, 5 * (ulong)Second, TimeSpan.FromSeconds(1), 4));
        Assert.True(double.IsNaN(Helm.Core.Sensors.Standard.CpuMath.ProcessShare(10, 5, TimeSpan.FromSeconds(1), 4)));
        Assert.True(double.IsNaN(Helm.Core.Sensors.Standard.CpuMath.ProcessShare(0, 5, TimeSpan.Zero, 4)));
    }

    [Fact]
    public void Cpu_counter_going_backwards_gives_nan_then_recovers()
    {
        var index = _source.Add(100, 1, "p", cpuTicks: 10 * Second);
        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.FromSeconds(1));
        Tick(tracker);

        _source.Update(index, c => c with { CpuTimeTicks = 5 * Second });
        Advance(tracker, 1);
        Assert.True(double.IsNaN(Find(tracker, 100).CpuPercent));

        _source.Update(index, c => c with { CpuTimeTicks = c.CpuTimeTicks + (Second / 2) });
        Advance(tracker, 1);
        Assert.Equal(50, Find(tracker, 100).CpuPercent);
    }

    [Fact]
    public void A_reused_pid_with_another_start_time_is_a_new_process()
    {
        var index = _source.Add(100, 1, "old.exe", cpuTicks: 0);
        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.FromSeconds(1));
        Tick(tracker);
        Assert.Equal(1, _source.DetailCalls);

        // Same pid, later start, and a CPU counter that happens to be higher: without the start time in the key
        // this would be a 100 % CPU "delta" under the old name.
        _source.Processes.Clear();
        _source.Add(100, 2, "new.exe", cpuTicks: 9 * Second);
        Advance(tracker, 1);

        var process = Find(tracker, 100);
        Assert.Equal("new.exe", process.Name);
        Assert.Equal(2, process.StartTimeTicks);
        Assert.True(double.IsNaN(process.CpuPercent));
        Assert.Equal(2, _source.DetailCalls);
    }

    [Fact]
    public void Gone_processes_are_removed_and_forgotten()
    {
        _source.Add(100, 1, "a", cpuTicks: 0);
        _source.Add(200, 1, "b", cpuTicks: 0);
        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.FromSeconds(1));
        Tick(tracker);

        var b = _source.Processes[1];
        _source.Processes.RemoveAt(1);
        Advance(tracker, 1);
        Assert.Equal(100, Assert.Single(tracker.Latest.Processes).ProcessId);

        // If the old state had been kept, the reappearing entry would get a rate (and no new details lookup).
        _source.Processes.Add(b with { CpuTimeTicks = Second / 2 });
        var detailCalls = _source.DetailCalls;
        Advance(tracker, 1);
        Assert.True(double.IsNaN(Find(tracker, 200).CpuPercent));
        Assert.Equal(detailCalls + 1, _source.DetailCalls);
    }

    [Fact]
    public void Cumulative_counters_are_reported_next_to_their_rates()
    {
        // Task Manager's Details columns (I/O reads, I/O read bytes, page faults, ...) count since the process started.
        _source.SupportedFields = FakeProcessSource.AllFields | ProcessFields.IoOther | ProcessFields.IoOperations |
            ProcessFields.PageFaults;
        var index = _source.Add(100, 1, "io", ioRead: 1_000, ioWrite: 50);
        _source.Update(index, c => c with
        {
            IoOtherBytes = 7, IoReadOperations = 10, IoWriteOperations = 20, IoOtherOperations = 30, PageFaults = 40,
        });
        var denied = _source.Add(200, 1, "denied", ioRead: 5, ioWrite: 5);
        _source.Update(denied, c => c with { Missing = ProcessFields.IoOperations | ProcessFields.PageFaults });
        using var tracker = Create(interval: TimeSpan.FromSeconds(1));

        Tick(tracker);

        var totals = Find(tracker, 100).Extended!;
        Assert.Equal(1_000UL, totals.IoReadBytesTotal);
        Assert.Equal(50UL, totals.IoWriteBytesTotal);
        Assert.Equal(7UL, totals.IoOtherBytesTotal);
        Assert.Equal(10UL, totals.IoReadOperationsTotal);
        Assert.Equal(20UL, totals.IoWriteOperationsTotal);
        Assert.Equal(30UL, totals.IoOtherOperationsTotal);
        Assert.Equal(40UL, totals.PageFaultsTotal);

        // Counters the source could not read for one process stay unavailable there, not a made-up total.
        var other = Find(tracker, 200);
        Assert.False(other.Has(ProcessFields.IoOperations));
        Assert.False(other.Has(ProcessFields.PageFaults));
        Assert.Equal(0UL, other.Extended!.IoReadOperationsTotal);
    }

    [Fact]
    public void Io_rates_are_bytes_per_second_over_the_interval()
    {
        var index = _source.Add(100, 1, "io", ioRead: 1_000, ioWrite: 50);
        using var tracker = Create(interval: TimeSpan.FromSeconds(2));
        Tick(tracker);

        _source.Update(index, c => c with { IoReadBytes = 5_000, IoWriteBytes = 1_050 });
        Advance(tracker, 2);

        var process = Find(tracker, 100);
        Assert.Equal(2_000, process.IoReadRate);
        Assert.Equal(500, process.IoWriteRate);
    }

    [Fact]
    public void Unsupported_fields_stay_nan()
    {
        _source.SupportedFields = ProcessFields.WorkingSet;
        var index = _source.Add(100, 1, "p", cpuTicks: 0, ioRead: 0);
        using var tracker = Create(interval: TimeSpan.FromSeconds(1));
        Tick(tracker);
        _source.Update(index, c => c with { CpuTimeTicks = Second, IoReadBytes = 100 });
        Advance(tracker, 1);

        var process = Find(tracker, 100);
        Assert.Equal(ProcessFields.WorkingSet, tracker.Latest.Fields);
        Assert.True(double.IsNaN(process.CpuPercent));
        Assert.True(double.IsNaN(process.IoReadRate));
        Assert.True(double.IsNaN(process.IoWriteRate));
    }

    [Fact]
    public void Fields_missing_for_one_process_are_nan_for_that_process_only()
    {
        // Another user's I/O on Linux, or a foreign process's task info on macOS: unknown is not zero.
        var denied = _source.Add(100, 1, "denied", cpuTicks: 0, ioRead: 0);
        var own = _source.Add(200, 1, "own", cpuTicks: 0, ioRead: 0);
        _source.Update(denied, c => c with { Missing = ProcessFields.IoBytes | ProcessFields.CpuTime });
        using var tracker = Create(interval: TimeSpan.FromSeconds(1));
        Tick(tracker);
        _source.Update(denied, c => c with { CpuTimeTicks = Second, IoReadBytes = 100 });
        _source.Update(own, c => c with { CpuTimeTicks = Second, IoReadBytes = 100 });
        Advance(tracker, 1);

        Assert.True(double.IsNaN(Find(tracker, 100).CpuPercent));
        Assert.True(double.IsNaN(Find(tracker, 100).IoReadRate));
        Assert.False(double.IsNaN(Find(tracker, 200).CpuPercent));
        Assert.Equal(100, Find(tracker, 200).IoReadRate);
    }

    [Fact]
    public void A_read_that_missed_a_counter_gives_no_rate_over_the_gap()
    {
        // Regression: the previous value from before the gap was kept, so the next rate covered two intervals as if
        // they were one (here 200 % CPU and twice the I/O rate).
        var index = _source.Add(100, 1, "flaky", cpuTicks: 0, ioRead: 0);
        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.FromSeconds(1));
        Tick(tracker);

        _source.Update(index, c => c with { CpuTimeTicks = Second, IoReadBytes = 1_000,
            Missing = ProcessFields.CpuTime | ProcessFields.IoBytes });
        Advance(tracker, 1);
        _source.Update(index, c => c with { CpuTimeTicks = 2 * Second, IoReadBytes = 2_000, Missing = ProcessFields.None });
        Advance(tracker, 1);

        Assert.True(double.IsNaN(Find(tracker, 100).CpuPercent));
        Assert.True(double.IsNaN(Find(tracker, 100).IoReadRate));

        _source.Update(index, c => c with { CpuTimeTicks = (5 * Second) / 2, IoReadBytes = 2_500 });
        Advance(tracker, 1);
        Assert.Equal(50, Find(tracker, 100).CpuPercent);
        Assert.Equal(500, Find(tracker, 100).IoReadRate);
    }

    [Fact]
    public void Memory_and_threads_missing_for_one_process_are_reported_unavailable_not_zero()
    {
        // macOS without root: proc_pidinfo refuses another user's task info; the source sets Missing.
        var denied = _source.Add(100, 1, "WindowServer", threads: 12);
        var own = _source.Add(200, 1, "own", threads: 3);
        const ProcessFields missing = ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
            ProcessFields.HandleCount;
        _source.Update(denied, c => c with { Missing = missing, WorkingSetBytes = 0, PrivateBytes = 0, ThreadCount = 0 });
        using var tracker = Create(interval: TimeSpan.FromSeconds(1));
        Tick(tracker);

        var snapshot = tracker.Latest;
        var deniedInfo = Find(tracker, 100);
        Assert.Equal(missing, deniedInfo.Unavailable);
        Assert.False(deniedInfo.Has(ProcessFields.WorkingSet));
        Assert.False(snapshot.Has(deniedInfo, ProcessFields.PrivateBytes));
        Assert.False(snapshot.Has(deniedInfo, ProcessFields.ThreadCount));
        Assert.True(snapshot.Has(deniedInfo, ProcessFields.StartTime));
        Assert.Equal(0, deniedInfo.HandleCount);

        var ownInfo = Find(tracker, 200);
        Assert.Equal(ProcessFields.None, ownInfo.Unavailable);
        Assert.True(snapshot.Has(ownInfo, ProcessFields.WorkingSet));
        Assert.Equal(4096UL, ownInfo.WorkingSetBytes);
        Assert.Equal(3, snapshot.ThreadCount);
    }

    [Fact]
    public void Missing_bits_for_fields_the_platform_never_reads_are_not_reported_per_process()
    {
        _source.SupportedFields = ProcessFields.WorkingSet | ProcessFields.CpuTime;
        var index = _source.Add(100, 1, "a");
        _source.Update(index, c => c with { Missing = ProcessFields.IoBytes | ProcessFields.WorkingSet });
        using var tracker = Create(interval: TimeSpan.FromSeconds(1));
        Tick(tracker);

        // I/O is not a platform field at all (snapshot.Fields says so); only the working set is per-process missing.
        Assert.Equal(ProcessFields.WorkingSet, Find(tracker, 100).Unavailable);
    }

    [Fact]
    public void Details_are_fetched_once_per_process()
    {
        _source.Add(100, 1, "a");
        _source.Add(200, 1, "b");
        using var tracker = Create(interval: TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            Advance(tracker, 1);
        }

        Assert.Equal(2, _source.DetailCalls);
    }

    [Fact]
    public void Unknown_details_are_retried_a_few_times_and_get_a_group_of_their_own()
    {
        _source.Add(100, 1, "a");
        _source.Add(200, 1, "b");
        _source.Details.Clear();
        using var tracker = Create(interval: TimeSpan.Zero);
        for (var i = 0; i < 6; i++)
        {
            Advance(tracker, 1);
        }

        Assert.Equal(6, _source.DetailCalls);
        var processes = tracker.Latest.Processes;
        Assert.All(processes, p => Assert.Equal(string.Empty, p.Name));
        Assert.NotEqual(processes[0].GroupKey, processes[1].GroupKey);
    }

    [Fact]
    public void Partial_details_returned_with_false_are_used_and_not_retried()
    {
        var source = new PartialDetailsSource();
        using var tracker = new ProcessTracker(source, 1, _time) { Interval = TimeSpan.Zero };
        for (var i = 0; i < 3; i++)
        {
            Advance(tracker, 1);
        }

        Assert.Equal(1, source.DetailCalls);
        Assert.Equal("System", Assert.Single(tracker.Latest.Processes).Name);
    }

    [Fact]
    public void Group_key_is_the_path_else_the_name_case_insensitive_where_the_os_is()
    {
        Assert.Equal(@"C:\APPS\APP.EXE", ProcessTracker.GroupKeyOf("app.exe", @"C:\Apps\app.exe", true));
        Assert.Equal(ProcessTracker.GroupKeyOf("x", @"c:\apps\APP.exe", true),
            ProcessTracker.GroupKeyOf("y", @"C:\Apps\app.EXE", true));
        Assert.Equal("/usr/bin/App", ProcessTracker.GroupKeyOf("App", "/usr/bin/App", false));
        Assert.NotEqual(ProcessTracker.GroupKeyOf("a", "/usr/bin/App", false),
            ProcessTracker.GroupKeyOf("a", "/usr/bin/app", false));
        Assert.Equal("SYSTEM", ProcessTracker.GroupKeyOf("System", null, true));
        Assert.Equal("kworker", ProcessTracker.GroupKeyOf("kworker", "", false));
    }

    [Fact]
    public void Processes_of_one_executable_share_a_group()
    {
        _source.Add(100, 1, "chrome.exe", @"C:\Chrome\chrome.exe");
        _source.Add(101, 1, "chrome.exe", @"C:\Chrome\chrome.exe");
        _source.Add(102, 1, "chrome.exe", @"D:\Other\chrome.exe");
        _source.Add(103, 1, "Registry");
        using var tracker = Create();
        Tick(tracker);

        Assert.Equal(Find(tracker, 100).GroupKey, Find(tracker, 101).GroupKey);
        Assert.NotEqual(Find(tracker, 100).GroupKey, Find(tracker, 102).GroupKey);
        Assert.Equal(ProcessTracker.GroupKeyOf("Registry", null, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()),
            Find(tracker, 103).GroupKey);
    }

    [Fact]
    public void Reads_only_when_the_interval_passed_with_jitter_tolerance()
    {
        _source.Add(100, 1, "p");
        using var tracker = Create(interval: TimeSpan.FromSeconds(2));
        Tick(tracker);
        Assert.Equal(1, _source.ReadCount);

        Advance(tracker, 1);
        Assert.Equal(1, _source.ReadCount);

        // 1.9 s after the first read: a tick that arrived a little early still counts.
        _time.AdvanceSeconds(0.9);
        Tick(tracker);
        Assert.Equal(2, _source.ReadCount);

        tracker.Interval = TimeSpan.Zero;
        Tick(tracker);
        Tick(tracker);
        Assert.Equal(4, _source.ReadCount);
    }

    [Fact]
    public void Interval_rejects_negative_values()
    {
        using var tracker = Create();
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.Interval = TimeSpan.FromSeconds(-1));
        Assert.Equal(TimeSpan.FromSeconds(2), tracker.Interval);
    }

    [Fact]
    public void Disabled_tracker_does_not_read_and_resets_rates_when_enabled_again()
    {
        var index = _source.Add(100, 1, "p", cpuTicks: 0, ioRead: 0);
        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.FromSeconds(1));
        var updates = 0;
        tracker.Updated += () => updates++;
        Tick(tracker);
        var first = tracker.Latest;

        tracker.Enabled = false;
        for (var i = 0; i < 5; i++)
        {
            Advance(tracker, 1);
        }

        Assert.Equal(1, _source.ReadCount);
        Assert.Equal(1, updates);
        Assert.Same(first, tracker.Latest);

        // A rate over the 5 s pause would be shown as current; the first read after enabling has none.
        _source.Update(index, c => c with { CpuTimeTicks = 5 * Second, IoReadBytes = 500 });
        tracker.Enabled = true;
        Tick(tracker);
        Assert.Equal(2, _source.ReadCount);
        Assert.True(double.IsNaN(Find(tracker, 100).CpuPercent));
        Assert.True(double.IsNaN(Find(tracker, 100).IoReadRate));

        _source.Update(index, c => c with { CpuTimeTicks = c.CpuTimeTicks + (Second / 4), IoReadBytes = 600 });
        Advance(tracker, 1);
        Assert.Equal(25, Find(tracker, 100).CpuPercent);
        Assert.Equal(100, Find(tracker, 100).IoReadRate);
    }

    [Fact]
    public void Failed_read_keeps_the_list_and_the_next_rate_uses_the_real_elapsed_time()
    {
        var index = _source.Add(100, 1, "p", cpuTicks: 0);
        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.FromSeconds(1));
        var updates = 0;
        tracker.Updated += () => updates++;
        Tick(tracker);
        var first = tracker.Latest;

        _source.Fail = true;
        Advance(tracker, 1);
        Assert.Same(first, tracker.Latest);
        Assert.Equal(1, updates);

        _source.Fail = false;
        _source.Update(index, c => c with { CpuTimeTicks = Second });
        Advance(tracker, 1);
        Assert.Equal(2, updates);
        Assert.Equal(50, Find(tracker, 100).CpuPercent);
    }

    [Fact]
    public void Duplicate_entries_from_the_source_are_listed_once()
    {
        _source.Add(100, 1, "p");
        _source.Processes.Add(_source.Processes[0]);
        using var tracker = Create();
        Tick(tracker);

        Assert.Single(tracker.Latest.Processes);
    }

    [Fact]
    public void Disposed_tracker_ignores_samples()
    {
        _source.Add(100, 1, "p");
        var tracker = Create();
        tracker.Dispose();
        Tick(tracker);

        Assert.Equal(0, _source.ReadCount);
        Assert.Same(ProcessSnapshot.Empty, tracker.Latest);
    }

    [Fact]
    public async Task Latest_is_always_a_complete_snapshot_for_readers_on_other_threads()
    {
        // Every read publishes 300 processes whose CPU times all advance by the same amount, so every published
        // snapshot is uniform. A torn or half-built snapshot would show mixed values or a short list.
        for (var pid = 1; pid <= 300; pid++)
        {
            _source.Add(pid, 1, "p", cpuTicks: 0);
        }

        using var tracker = Create(logicalProcessors: 1, interval: TimeSpan.Zero);
        using var readerStarted = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var checkedSnapshots = 0;
        var reader = Task.Run(() =>
        {
            readerStarted.Set();
            while (!stop.IsCancellationRequested)
            {
                var snapshot = tracker.Latest;
                if (snapshot.Processes.Count == 0)
                {
                    continue;
                }

                Assert.Equal(300, snapshot.Processes.Count);
                var cpu = snapshot.Processes[0].CpuPercent;
                foreach (var process in snapshot.Processes)
                {
                    Assert.Equal(cpu, process.CpuPercent);
                }

                Interlocked.Increment(ref checkedSnapshots);
            }
        });

        Assert.True(readerStarted.Wait(TimeSpan.FromSeconds(5)));
        for (var i = 1; i <= 200 || Volatile.Read(ref checkedSnapshots) == 0; i++)
        {
            for (var p = 0; p < _source.Processes.Count; p++)
            {
                _source.Update(p, c => c with { CpuTimeTicks = c.CpuTimeTicks + (ulong)(i % 10 * Second / 10) });
            }

            Advance(tracker, 1);
            if (i > 200)
            {
                Thread.Yield();
                if (i > 10_000)
                {
                    break;
                }
            }
        }

        await stop.CancelAsync();
        await reader;
        Assert.True(Volatile.Read(ref checkedSnapshots) > 0);
    }

    [Fact]
    public void A_tick_that_does_not_read_allocates_nothing()
    {
        for (var pid = 1; pid <= 400; pid++)
        {
            _source.Add(pid, 1, "p");
        }

        using var tracker = Create(interval: TimeSpan.FromHours(1));
        tracker.Updated += static () => { };
        Tick(tracker);
        Tick(tracker);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            Tick(tracker);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1, _source.ReadCount);

        tracker.Enabled = false;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            Tick(tracker);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void A_steady_read_of_750_idle_processes_allocates_only_the_snapshot()
    {
        for (var pid = 1; pid <= 750; pid++)
        {
            _source.Add(pid, 1, "p", @"C:\p.exe", cpuTicks: (ulong)pid);
        }

        using var tracker = Create(interval: TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            Advance(tracker, 1);
        }

        var first = tracker.Latest.Processes;
        var perRead = MeasureReads(tracker, change: null);
        output.WriteLine($"Bytes per read for 750 idle processes: {perRead}");

        // Unchanged processes keep their records: only the array (8 bytes per process) and the snapshot are new
        // (before records were shared: 108,104 bytes per read, a new 128-byte record per process).
        Assert.InRange(perRead, 750 * 8, (750 * 8) + 512);
        Assert.Same(first[10], tracker.Latest.Processes[10]);
        Assert.Same(first[10].Extended, tracker.Latest.Processes[10].Extended);
    }

    [Fact]
    public void A_steady_read_of_750_busy_processes_allocates_only_the_new_records()
    {
        for (var pid = 1; pid <= 750; pid++)
        {
            _source.Add(pid, 1, "p", @"C:\p.exe", cpuTicks: (ulong)pid);
        }

        using var tracker = Create(interval: TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            Advance(tracker, 1);
        }

        var perRead = MeasureReads(tracker, change: c => c with
        {
            CpuTimeTicks = c.CpuTimeTicks + 1_000,
            WorkingSetBytes = c.WorkingSetBytes + 4096,
        });
        output.WriteLine($"Bytes per read for 750 processes that all changed: {perRead}");

        // Per process a ProcessInfo (136 bytes) and a ProcessExtendedInfo (272 bytes, with the cumulative counters and
        // the session user and services references), plus the array and the snapshot: about 310 KB. More would mean
        // per-process garbage besides the records.
        Assert.InRange(perRead, 750 * (136 + 272), (750 * (136 + 272 + 8)) + 512);
    }

    private long MeasureReads(ProcessTracker tracker, Func<ProcessCounters, ProcessCounters>? change)
    {
        const int Reads = 20;
        long total = 0;
        for (var i = 0; i < Reads; i++)
        {
            if (change is not null)
            {
                for (var p = 0; p < _source.Processes.Count; p++)
                {
                    _source.Update(p, change);
                }
            }

            _time.AdvanceSeconds(1);
            var before = GC.GetAllocatedBytesForCurrentThread();
            Tick(tracker);
            total += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        return total / Reads;
    }

    private ProcessTracker Create(int logicalProcessors = 8, TimeSpan? interval = null)
    {
        var tracker = new ProcessTracker(_source, logicalProcessors, _time);
        if (interval is { } value)
        {
            tracker.Interval = value;
        }

        return tracker;
    }

    private void Tick(ProcessTracker tracker) => TrackerDriver.Tick(tracker, _time);

    private void Advance(ProcessTracker tracker, double seconds)
    {
        _time.AdvanceSeconds(seconds);
        Tick(tracker);
    }

    private static ProcessInfo Find(ProcessTracker tracker, int pid) =>
        tracker.Latest.Processes.Single(p => p.ProcessId == pid);

    /// <summary>A source that, like Windows for protected processes, returns false with a name-only details record.</summary>
    private sealed class PartialDetailsSource : IProcessSource
    {
        public int DetailCalls { get; private set; }

        public ProcessFields SupportedFields => FakeProcessSource.AllFields;

        public bool Read(List<ProcessCounters> processes)
        {
            processes.Clear();
            processes.Add(new ProcessCounters { ProcessId = 4 });
            return true;
        }

        public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details)
        {
            DetailCalls++;
            details = new ProcessDetails("System", null, null, null);
            return false;
        }
    }
}
