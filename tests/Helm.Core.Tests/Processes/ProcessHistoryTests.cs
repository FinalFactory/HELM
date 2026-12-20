using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.Tests.Fakes;
using Helm.Core.Tests.History;

namespace Helm.Core.Tests.Processes;

/// <summary>Per-process history: top-N recording, threshold, GetTop, Read and persistence, on a fake clock.</summary>
public sealed class ProcessHistoryTests
{
    private const ulong MiB = 1UL << 20;
    private const ProcessFields Fields = ProcessFields.CpuTime | ProcessFields.PrivateBytes | ProcessFields.WorkingSet;

    private readonly FakeTimeProvider _time = new();

    private ProcessHistory Create(string? path = null, int topN = 10, double threshold = 5, long maxBytes = 0) =>
        new(new ProcessHistoryOptions
        {
            FilePath = path,
            TimeProvider = _time,
            TopN = topN,
            BackgroundThresholdPercent = threshold,
            MaxFileBytes = maxBytes > 0 ? maxBytes : ProcessHistoryOptions.DefaultMaxFileBytes,
        });

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>A snapshot at the current fake time; each process is (group, name, cpu %, private MiB).</summary>
    private ProcessSnapshot Snapshot(params (string Group, string Name, double Cpu, double MemoryMiB)[] processes) =>
        Snapshot(Fields, processes);

    private ProcessSnapshot Snapshot(ProcessFields fields,
        params (string Group, string Name, double Cpu, double MemoryMiB)[] processes) =>
        new(Now, fields, [.. processes.Select(static (p, i) => new ProcessInfo(100 + i, 1, 1000 + i, p.Name,
            "/usr/bin/" + p.Name, "user", p.Group, p.Cpu, (ulong)(p.MemoryMiB * MiB), (ulong)(p.MemoryMiB * MiB), 1, 0,
            double.NaN, double.NaN))]);

    [Fact]
    public void Groups_are_summed_and_returned_by_cpu()
    {
        using var history = Create();
        history.Record(Snapshot(
            ("/usr/bin/firefox", "firefox", 10, 100), ("/usr/bin/firefox", "firefox", 15, 200),
            ("/usr/bin/rider", "rider", 40, 1000), ("/usr/bin/git", "git", 1, 10)));

        var top = history.GetTop(Now, 5);

        Assert.Equal(["rider", "firefox", "git"], top.Select(static e => e.Name));
        Assert.Equal(40, top[0].CpuPercent, 3);
        Assert.Equal(25, top[1].CpuPercent, 3);
        Assert.Equal(300 * MiB, top[1].MemoryBytes, 1);
        Assert.Equal("/usr/bin/firefox", top[1].GroupKey);
    }

    [Fact]
    public void A_group_with_a_process_whose_memory_could_not_be_read_has_no_memory_sum()
    {
        using var history = Create();
        var snapshot = Snapshot(("/usr/bin/mds", "mds", 20, 100), ("/usr/bin/mds", "mds", 10, 50),
            ("/usr/bin/own", "own", 40, 10));
        // macOS without root: the second mds process is root's, its memory reads as 0 and is flagged unavailable.
        var processes = snapshot.Processes.ToArray();
        processes[1] = processes[1] with { PrivateBytes = 0, WorkingSetBytes = 0, Unavailable = ProcessFields.PrivateBytes | ProcessFields.WorkingSet };
        history.Record(new ProcessSnapshot(snapshot.Time, snapshot.Fields, processes));

        var top = history.GetTop(Now, 5);

        Assert.Equal(["own", "mds"], top.Select(static e => e.Name));
        Assert.Equal(10 * MiB, top[0].MemoryBytes, 1);
        Assert.True(double.IsNaN(top[1].MemoryBytes), "100 MiB would be a made-up sum");
        Assert.Equal(30, top[1].CpuPercent, 3);
    }

    [Fact]
    public void Only_the_top_n_groups_are_recorded()
    {
        using var history = Create(topN: 2);
        history.Record(Snapshot(("a", "a", 30, 1), ("b", "b", 20, 1), ("c", "c", 10, 1), ("d", "d", 50, 1)));

        Assert.Equal(["d", "a"], history.GetTop(Now, 10).Select(static e => e.Name));
        Assert.Equal(["d"], history.GetTop(Now, 1).Select(static e => e.Name));
    }

    [Fact]
    public void In_the_background_only_groups_above_the_threshold_are_recorded()
    {
        using var history = Create(threshold: 5);
        history.Background = true;
        history.Record(Snapshot(("busy", "busy", 12, 1), ("quiet", "quiet", 4.9, 1), ("edge", "edge", 5, 1)));

        Assert.Equal(["busy"], history.GetTop(Now, 10).Select(static e => e.Name));
    }

    [Fact]
    public void In_the_foreground_every_busy_group_counts_but_idle_ones_do_not()
    {
        using var history = Create(threshold: 5);
        history.Record(Snapshot(("busy", "busy", 12, 1), ("quiet", "quiet", 0.5, 1), ("idle", "idle", 0, 1),
            ("new", "new", double.NaN, 1)));

        Assert.Equal(["busy", "quiet"], history.GetTop(Now, 10).Select(static e => e.Name));
    }

    [Fact]
    public void Nothing_is_recorded_while_disabled_or_with_top_n_zero()
    {
        using var history = Create();
        history.Enabled = false;
        history.Record(Snapshot(("a", "a", 30, 1)));
        history.Configure(enabled: true, topN: 0, backgroundThresholdPercent: 5, background: false);
        _time.AdvanceSeconds(1);
        history.Record(Snapshot(("a", "a", 30, 1)));

        Assert.Empty(history.GetTop(Now, 10));
    }

    [Fact]
    public void Memory_is_unknown_when_the_platform_does_not_report_private_bytes()
    {
        using var history = Create();
        history.Record(Snapshot(ProcessFields.CpuTime | ProcessFields.WorkingSet, ("a", "a", 30, 64)));

        var entry = Assert.Single(history.GetTop(Now, 10));
        Assert.Equal(30, entry.CpuPercent, 3);
        Assert.True(double.IsNaN(entry.MemoryBytes));
    }

    [Fact]
    public void Get_top_averages_the_bucket_containing_the_moment()
    {
        using var history = Create();
        // Five samples, 2 s apart, all inside the first 10 s bucket.
        for (var i = 0; i < 5; i++)
        {
            history.Record(Snapshot(("a", "a", 10 * (i + 1), 1)));
            _time.AdvanceSeconds(2);
        }

        var entry = Assert.Single(history.GetTop(FakeTimeProvider.Epoch + TimeSpan.FromSeconds(7), 10));
        Assert.Equal(30, entry.CpuPercent, 3);

        // Before the first sample and after "now" there is no bucket with data in any tier.
        Assert.Empty(history.GetTop(FakeTimeProvider.Epoch - TimeSpan.FromSeconds(1), 10));
        Assert.Empty(history.GetTop(Now + TimeSpan.FromMinutes(10), 10));
    }

    [Fact]
    public void A_moment_between_sparse_background_samples_falls_back_to_the_coarser_bucket()
    {
        using var history = Create();
        history.Background = true;
        history.Record(Snapshot(("a", "a", 20, 1)));
        _time.AdvanceSeconds(30);
        history.Record(Snapshot(("a", "a", 40, 1), ("b", "b", 10, 1)));
        _time.AdvanceSeconds(30);

        // 15 s after the start lies in an empty 10 s bucket; the 2 min bucket holds both samples.
        var top = history.GetTop(FakeTimeProvider.Epoch + TimeSpan.FromSeconds(15), 10);

        Assert.Equal(["a", "b"], top.Select(static e => e.Name));
        Assert.Equal(30, top[0].CpuPercent, 3);
        Assert.Equal(10, top[1].CpuPercent, 3);
    }

    [Fact]
    public void Read_returns_one_groups_metric_over_a_range()
    {
        using var history = Create();
        for (var i = 0; i < 3; i++)
        {
            history.Record(Snapshot(("a", "a", 10 + i, 100 + i)));
            _time.AdvanceSeconds(10);
        }

        var buffer = new HistoryPoint[16];
        var count = history.Read("a", ProcessMetric.Cpu, FakeTimeProvider.Epoch, Now, TimeSpan.FromSeconds(10), buffer);
        Assert.True(count >= 3, $"{count} points");
        Assert.Equal([10.0, 11, 12], buffer[..3].Select(static p => p.Average));

        count = history.Read("a", ProcessMetric.Memory, FakeTimeProvider.Epoch, FakeTimeProvider.Epoch,
            TimeSpan.FromSeconds(10), buffer);
        Assert.Equal(1, count);
        Assert.Equal(100.0 * MiB, buffer[0].Average, 1);
        Assert.Equal(0, history.Read("unknown", ProcessMetric.Cpu, FakeTimeProvider.Epoch, Now,
            TimeSpan.FromSeconds(10), buffer));
    }

    [Fact]
    public void A_group_without_a_name_is_named_after_its_key()
    {
        using var history = Create();
        history.Record(Snapshot(("/opt/tool/worker", "", 30, 1), ("\0123:456", "", 20, 1)));

        Assert.Equal(["worker", "123:456"], history.GetTop(Now, 10).Select(static e => e.Name));
    }

    [Fact]
    public void History_and_names_survive_a_restart()
    {
        using var file = new TempHistoryFile();
        var path = Path.Combine(file.Folder, ProcessHistoryOptions.DefaultFileName);
        using (var history = Create(path))
        {
            history.Record(Snapshot(("/usr/bin/rider", "Rider", 40, 1000), ("/usr/bin/git", "git", 10, 10)));
            Assert.True(history.FileBytes > 0);
        }

        Assert.True(File.Exists(ProcessHistoryOptions.NamesPath(path)));
        using var reopened = Create(path);
        Assert.Null(reopened.Diagnostic);
        var top = reopened.GetTop(FakeTimeProvider.Epoch, 10);
        Assert.Equal(["Rider", "git"], top.Select(static e => e.Name));
        Assert.Equal(1000.0 * MiB, top[0].MemoryBytes, 1);

        // Recording goes on into the same groups after the restart.
        _time.AdvanceSeconds(20);
        reopened.Record(Snapshot(("/usr/bin/rider", "Rider", 60, 1000)));
        Assert.Equal(60, Assert.Single(reopened.GetTop(Now, 10)).CpuPercent, 3);
    }

    [Fact]
    public void A_corrupt_name_file_is_reported_and_history_goes_on()
    {
        using var file = new TempHistoryFile();
        var path = Path.Combine(file.Folder, ProcessHistoryOptions.DefaultFileName);
        using (var history = Create(path))
        {
            history.Record(Snapshot(("a", "a", 40, 1)));
        }

        File.WriteAllBytes(ProcessHistoryOptions.NamesPath(path), [1, 2, 3]);
        using var reopened = Create(path);

        Assert.Contains("could not be read", reopened.Diagnostic, StringComparison.Ordinal);
        Assert.Empty(reopened.GetTop(FakeTimeProvider.Epoch, 10));
        _time.AdvanceSeconds(20);
        reopened.Record(Snapshot(("a", "a", 40, 1)));
        Assert.Single(reopened.GetTop(Now, 10));
    }

    [Fact]
    public void When_full_the_group_seen_longest_ago_makes_room_and_is_forgotten_by_name()
    {
        using var file = new TempHistoryFile();
        var path = Path.Combine(file.Folder, ProcessHistoryOptions.DefaultFileName);
        var perGroup = 2 * HistoryLayout.BytesPerSensor(ProcessHistoryOptions.DefaultTiers);
        using (var history = Create(path, maxBytes: HistoryLayout.HeaderBytes + 2 * perGroup))
        {
            Assert.Equal(2, history.GroupCapacity);
            history.Record(Snapshot(("old", "old", 10, 1)));
            _time.AdvanceSeconds(10);
            history.Record(Snapshot(("mid", "mid", 10, 1)));
            _time.AdvanceSeconds(10);
            history.Record(Snapshot(("new", "new", 10, 1)));

            Assert.Equal(["mid", "new"], history.GetTop(FakeTimeProvider.Epoch, 10).Select(static e => e.Name)
                .Order(StringComparer.Ordinal));
        }

        using var reopened = Create(path, maxBytes: HistoryLayout.HeaderBytes + 2 * perGroup);
        Assert.Equal(["mid", "new"], reopened.GetTop(FakeTimeProvider.Epoch, 10).Select(static e => e.Name)
            .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Recording_known_groups_allocates_nothing()
    {
        using var history = Create();
        var snapshots = new ProcessSnapshot[20];
        for (var i = 0; i < snapshots.Length; i++)
        {
            snapshots[i] = new ProcessSnapshot(Now + TimeSpan.FromSeconds(2 * i), Fields,
                [.. Enumerable.Range(0, 300).Select(static p => new ProcessInfo(p, 1, p, "p" + (p % 40),
                    null, null, "group" + (p % 40), p % 7, 1 << 20, 1 << 20, 1, 0, double.NaN, double.NaN))]);
        }

        history.Record(snapshots[0]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i < snapshots.Length; i++)
        {
            history.Record(snapshots[i]);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Tiers_finer_than_the_process_interval_are_dropped()
    {
        var tiers = ProcessHistoryOptions.TiersFor(HistoryStoreOptions.DefaultTiers, TimeSpan.FromSeconds(2));
        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(2)], tiers.Select(static t => t.Resolution));

        var coarsest = ProcessHistoryOptions.TiersFor(HistoryStoreOptions.DefaultTiers, TimeSpan.FromHours(1));
        Assert.Equal([TimeSpan.FromMinutes(2)], coarsest.Select(static t => t.Resolution));
    }

    [Fact]
    public async Task Reads_are_safe_while_recording()
    {
        using var history = Create();
        var snapshots = Enumerable.Range(0, 200).Select(i => new ProcessSnapshot(Now + TimeSpan.FromSeconds(i), Fields,
            [.. Enumerable.Range(0, 30).Select(p => new ProcessInfo(p, 1, p, "p" + p, null, null, "g" + ((p + i) % 50),
                1 + p, 1 << 20, 1 << 20, 1, 0, double.NaN, double.NaN))])).ToArray();
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var reader = Task.Run(() =>
        {
            // Start reading before the writer starts: on a fast machine all 200 recordings can otherwise finish
            // before this task is even scheduled, and the test would check nothing concurrent.
            var reads = 0;
            started.Set();
            do
            {
                foreach (var entry in history.GetTop(Now + TimeSpan.FromSeconds(reads % 200), 10))
                {
                    Assert.False(double.IsNaN(entry.CpuPercent));
                    Assert.NotEmpty(entry.Name);
                }

                reads++;
            }
            while (!stop.IsCancellationRequested);

            return reads;
        });
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        foreach (var snapshot in snapshots)
        {
            history.Record(snapshot);
        }

        stop.Cancel();
        Assert.True(await reader > 0);
    }
}
