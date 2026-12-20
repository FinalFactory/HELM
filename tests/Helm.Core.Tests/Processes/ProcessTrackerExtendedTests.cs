using Helm.Core.Processes;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.Processes;

/// <summary>The Task-Manager-level values (<see cref="ProcessExtendedInfo"/>), metric sources and expensive fields.</summary>
public sealed class ProcessTrackerExtendedTests
{
    private const long Second = TimeSpan.TicksPerSecond;

    private const ProcessFields ExtendedFields = ProcessFields.PeakWorkingSet | ProcessFields.PageFaults |
        ProcessFields.CommitBytes | ProcessFields.PoolBytes | ProcessFields.BasePriority | ProcessFields.SessionId |
        ProcessFields.IoOther | ProcessFields.IoOperations | ProcessFields.Status | ProcessFields.GuiObjects;

    private readonly FakeTimeProvider _time = new();
    private readonly FakeProcessSource _source = new() { SupportedFields = FakeProcessSource.AllFields | ExtendedFields };

    [Fact]
    public void Extended_values_come_from_the_counters_with_rates_and_deltas()
    {
        var index = _source.Add(100, 1, "app", cpuTicks: 3 * Second);
        _source.Update(index, c => c with
        {
            PeakWorkingSetBytes = 9_000,
            PageFaults = 1_000,
            CommitBytes = 5_000,
            PagedPoolBytes = 300,
            NonPagedPoolBytes = 40,
            BasePriority = 8,
            SessionId = 1,
            IoOtherBytes = 100,
            IoReadOperations = 10,
            IoWriteOperations = 20,
            IoOtherOperations = 30,
            Status = ProcessStatus.Suspended,
            GdiObjects = 12,
            UserObjects = 34,
        });
        _source.Details[(100, 1)] = new ProcessDetails("app", "/opt/app", null, "alice", IsElevated: true,
            ProcessArchitecture.X86, "The App");
        using var tracker = Create();
        Tick(tracker);

        var first = Find(tracker).Extended!;
        Assert.Equal(TimeSpan.FromSeconds(3), first.CpuTime);
        Assert.Equal(9_000UL, first.PeakWorkingSetBytes);
        Assert.Equal(5_000UL, first.CommitBytes);
        Assert.Equal(300UL, first.PagedPoolBytes);
        Assert.Equal(40UL, first.NonPagedPoolBytes);
        Assert.Equal(8, first.BasePriority);
        Assert.Equal(1, first.SessionId);
        Assert.Equal(ProcessStatus.Suspended, first.Status);
        Assert.Equal(12, first.GdiObjects);
        Assert.Equal(34, first.UserObjects);
        Assert.True(first.IsElevated);
        Assert.Equal(ProcessArchitecture.X86, first.Architecture);
        Assert.Equal("The App", first.Description);
        // First sample: no rates, no deltas.
        Assert.True(double.IsNaN(first.PageFaultRate));
        Assert.True(double.IsNaN(first.IoOtherRate));
        Assert.True(double.IsNaN(first.IoReadOperationRate));
        Assert.Equal(0, first.PrivateBytesDelta);
        Assert.Equal(0, first.WorkingSetDelta);
        Assert.True(double.IsNaN(first.GpuPercent));
        Assert.True(double.IsNaN(first.NetworkReceiveRate));

        _source.Update(index, c => c with
        {
            PageFaults = 1_400,
            IoOtherBytes = 900,
            IoReadOperations = 30,
            IoWriteOperations = 60,
            IoOtherOperations = 31,
            PrivateBytes = c.PrivateBytes - 48,
            WorkingSetBytes = c.WorkingSetBytes + 4_096,
        });
        Advance(tracker, 2);

        var second = Find(tracker).Extended!;
        Assert.Equal(200, second.PageFaultRate);
        Assert.Equal(400, second.IoOtherRate);
        Assert.Equal(10, second.IoReadOperationRate);
        Assert.Equal(20, second.IoWriteOperationRate);
        Assert.Equal(0.5, second.IoOtherOperationRate);
        Assert.Equal(-48, second.PrivateBytesDelta);
        Assert.Equal(4_096, second.WorkingSetDelta);
        Assert.Equal(ProcessFields.None, Find(tracker).Unavailable);
    }

    [Fact]
    public void Session_user_and_services_come_from_the_details_and_empty_means_none()
    {
        _source.Add(100, 1, "svchost");
        _source.Add(200, 1, "daemon");
        _source.Details[(100, 1)] = new ProcessDetails("svchost", null, null, null, SessionUserName: "alice",
            Services: "Dnscache, nsi");
        _source.Details[(200, 1)] = new ProcessDetails("daemon", null, null, "root", SessionUserName: "",
            Services: "");
        using var tracker = Create();
        Tick(tracker);
        Advance(tracker, 1);

        var host = Find(tracker).Extended!;
        Assert.Equal("alice", host.SessionUserName);
        Assert.Equal("Dnscache, nsi", host.Services);

        var daemon = tracker.Latest.Processes.Single(p => p.ProcessId == 200).Extended!;
        Assert.Null(daemon.SessionUserName);
        Assert.Null(daemon.Services);
    }

    [Fact]
    public void Extended_fields_missing_for_one_process_are_unavailable_and_carry_no_values()
    {
        var index = _source.Add(100, 1, "denied");
        _source.Update(index, c => c with
        {
            PageFaults = 5,
            PagedPoolBytes = 10,
            GdiObjects = 3,
            Missing = ProcessFields.PageFaults | ProcessFields.PoolBytes | ProcessFields.GuiObjects,
        });
        using var tracker = Create();
        Tick(tracker);
        _source.Update(index, c => c with { PageFaults = 50 });
        Advance(tracker, 1);

        var process = Find(tracker);
        var snapshot = tracker.Latest;
        Assert.False(snapshot.Has(process, ProcessFields.PageFaults));
        Assert.False(snapshot.Has(process, ProcessFields.PoolBytes));
        Assert.False(snapshot.Has(process, ProcessFields.GuiObjects));
        Assert.True(snapshot.Has(process, ProcessFields.CommitBytes));
        Assert.True(double.IsNaN(process.Extended!.PageFaultRate));
        Assert.Equal(0UL, process.Extended.PagedPoolBytes);
        Assert.Equal(0, process.Extended.GdiObjects);
    }

    [Fact]
    public void Fields_the_platform_does_not_read_are_not_in_the_snapshot()
    {
        _source.SupportedFields = FakeProcessSource.AllFields;
        _source.Add(100, 1, "p");
        using var tracker = Create();
        Tick(tracker);

        Assert.Equal(FakeProcessSource.AllFields, tracker.Latest.Fields);
        Assert.False(tracker.Latest.Has(Find(tracker), ProcessFields.PageFaults));
        Assert.False(tracker.Latest.Has(Find(tracker), ProcessFields.Gpu));
    }

    [Fact]
    public void Gpu_merges_every_source_by_the_busiest_engine_and_absent_processes_use_none()
    {
        _source.Add(100, 1, "game");
        _source.Add(200, 1, "idle");
        var os = new FakeMetricSource(ProcessFields.Gpu);
        os.Values[100] = new ProcessMetrics { GpuPercent = 40, GpuEngine = "3D", GpuDedicatedBytes = 1_000, GpuSharedBytes = 50 };
        var vendor = new FakeMetricSource(ProcessFields.Gpu);
        vendor.Values[100] = new ProcessMetrics { GpuPercent = 55, GpuEngine = "VideoDecode", GpuDedicatedBytes = 800 };
        using var tracker = Create(os, vendor);
        Tick(tracker);

        Assert.True((tracker.Latest.Fields & ProcessFields.Gpu) != 0);
        var game = Find(tracker, 100).Extended!;
        Assert.Equal(55, game.GpuPercent);
        Assert.Equal("VideoDecode", game.GpuEngine);
        Assert.Equal(1_000UL, game.GpuDedicatedBytes);
        Assert.Equal(50UL, game.GpuSharedBytes);

        var idle = Find(tracker, 200);
        Assert.True(tracker.Latest.Has(idle, ProcessFields.Gpu));
        Assert.Equal(0, idle.Extended!.GpuPercent);
        Assert.Null(idle.Extended.GpuEngine);
    }

    [Fact]
    public void Gpu_is_unavailable_when_no_gpu_source_could_be_read_and_a_throwing_source_is_reported()
    {
        _source.Add(100, 1, "p");
        var failing = new FakeMetricSource(ProcessFields.Gpu) { Fail = true };
        var throwing = new FakeMetricSource(ProcessFields.Gpu) { Throw = true };
        using var tracker = Create(failing, throwing);
        Tick(tracker);

        var process = Find(tracker);
        Assert.False(tracker.Latest.Has(process, ProcessFields.Gpu));
        Assert.True(double.IsNaN(process.Extended!.GpuPercent));
        Assert.Contains("FakeMetricSource", tracker.Diagnostic, StringComparison.Ordinal);

        // One source back is enough.
        failing.Fail = false;
        failing.Values[100] = new ProcessMetrics { GpuPercent = 7 };
        Advance(tracker, 1);
        Assert.Equal(7, Find(tracker).Extended!.GpuPercent);
        Assert.True(tracker.Latest.Has(Find(tracker), ProcessFields.Gpu));
    }

    [Fact]
    public void A_gpu_source_that_does_not_know_the_percent_leaves_it_unknown_and_keeps_the_memory()
    {
        // Review finding: the merge started from 0 and NaN never replaced it, so "unknown" (Linux first sample,
        // Windows engines not read) became a measured 0 %.
        _source.Add(100, 1, "game");
        _source.Add(200, 1, "idle");
        var gpu = new FakeMetricSource(ProcessFields.Gpu);
        gpu.Values[100] = new ProcessMetrics { GpuPercent = double.NaN, GpuDedicatedBytes = 1_000, GpuSharedBytes = 20 };
        using var tracker = Create(gpu);
        Tick(tracker);

        var game = Find(tracker, 100);
        Assert.True(double.IsNaN(game.Extended!.GpuPercent));
        Assert.Null(game.Extended.GpuEngine);
        Assert.Equal(1_000UL, game.Extended.GpuDedicatedBytes);
        Assert.Equal(20UL, game.Extended.GpuSharedBytes);
        Assert.True(tracker.Latest.Has(game, ProcessFields.Gpu));

        // Not listed by a source that lists every process it sees: uses none.
        Assert.Equal(0, Find(tracker, 200).Extended!.GpuPercent);
    }

    [Fact]
    public void A_process_whose_gpu_use_no_source_knows_is_unavailable()
    {
        _source.Add(100, 1, "cuda");
        var gpu = new FakeMetricSource(ProcessFields.Gpu);
        gpu.Values[100] = new ProcessMetrics { GpuPercent = double.NaN };
        using var tracker = Create(gpu);
        Tick(tracker);

        var process = Find(tracker);
        Assert.False(tracker.Latest.Has(process, ProcessFields.Gpu));
        Assert.True(double.IsNaN(process.Extended!.GpuPercent));
    }

    [Fact]
    public void A_known_gpu_percent_from_one_source_wins_over_unknown_from_another()
    {
        _source.Add(100, 1, "game");
        var os = new FakeMetricSource(ProcessFields.Gpu);
        os.Values[100] = new ProcessMetrics { GpuPercent = double.NaN, GpuDedicatedBytes = 500 };
        var vendor = new FakeMetricSource(ProcessFields.Gpu);
        vendor.Values[100] = new ProcessMetrics { GpuPercent = 30, GpuEngine = "3D" };
        using var tracker = Create(os, vendor);
        Tick(tracker);

        var game = Find(tracker).Extended!;
        Assert.Equal(30, game.GpuPercent);
        Assert.Equal("3D", game.GpuEngine);
        Assert.Equal(500UL, game.GpuDedicatedBytes);
    }

    [Fact]
    public void Processes_a_source_cannot_see_are_unknown_when_absent_means_unknown()
    {
        // Review finding: Linux sources leave out other users' processes (and NVIDIA ones), which the tracker
        // showed as 0 B/s and 0 %.
        _source.Add(100, 1, "mine");
        _source.Add(200, 1, "other user's");
        var network = new FakeMetricSource(ProcessFields.Network) { AbsentMeansUnknown = true };
        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 0 };
        var gpu = new FakeMetricSource(ProcessFields.Gpu) { AbsentMeansUnknown = true };
        gpu.Values[100] = new ProcessMetrics { GpuPercent = 0 };
        using var tracker = Create(network, gpu);
        Tick(tracker);
        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 2_000 };
        Advance(tracker, 1);

        var mine = Find(tracker, 100);
        Assert.True(tracker.Latest.Has(mine, ProcessFields.Network));
        Assert.Equal(2_000, mine.Extended!.NetworkReceiveRate);
        Assert.Equal(0, mine.Extended.GpuPercent);

        var other = Find(tracker, 200);
        Assert.False(tracker.Latest.Has(other, ProcessFields.Network));
        Assert.False(tracker.Latest.Has(other, ProcessFields.Gpu));
        Assert.True(double.IsNaN(other.Extended!.NetworkReceiveRate));
        Assert.True(double.IsNaN(other.Extended.NetworkSendRate));
        Assert.True(double.IsNaN(other.Extended.GpuPercent));

        // Seen again later: the first rate needs a baseline, so it is unknown once more instead of spanning the gap.
        network.Values[200] = new ProcessMetrics { NetworkReceivedBytes = 9_000 };
        Advance(tracker, 1);
        Assert.True(tracker.Latest.Has(Find(tracker, 200), ProcessFields.Network));
        Assert.True(double.IsNaN(Find(tracker, 200).Extended!.NetworkReceiveRate));
    }

    [Fact]
    public void Gpu_sources_are_read_only_while_their_fields_are_enabled()
    {
        _source.Add(100, 1, "p");
        var gpu = new FakeMetricSource(ProcessFields.Gpu);
        gpu.Values[100] = new ProcessMetrics { GpuPercent = 5 };
        var network = new FakeMetricSource(ProcessFields.Network);
        using var tracker = Create(gpu, network);
        Assert.Equal(ProcessFields.Gpu | ProcessFields.Network, tracker.EnabledMetricFields);
        tracker.EnabledMetricFields = ProcessFields.Network;
        Tick(tracker);

        Assert.Equal(0, gpu.Reads);
        Assert.Equal(1, network.Reads);
        Assert.Equal(ProcessFields.None, tracker.Latest.Fields & ProcessFields.Gpu);
        Assert.True(tracker.Latest.Has(Find(tracker), ProcessFields.Network));
        Assert.True(double.IsNaN(Find(tracker).Extended!.GpuPercent));

        // Back on: the first percent would be a rate over the whole pause, so it is unknown once.
        tracker.EnabledMetricFields = ProcessFields.Gpu | ProcessFields.Network;
        Advance(tracker, 1);
        Assert.Equal(1, gpu.Reads);
        Assert.True(double.IsNaN(Find(tracker).Extended!.GpuPercent));
        Advance(tracker, 1);
        Assert.Equal(5, Find(tracker).Extended!.GpuPercent);
        Assert.True(tracker.Latest.Has(Find(tracker), ProcessFields.Gpu));
    }

    [Fact]
    public void Network_rates_come_from_cumulative_bytes_per_process_and_start_time()
    {
        _source.Add(100, 1, "browser");
        _source.Add(200, 1, "quiet");
        var network = new FakeMetricSource(ProcessFields.Network);
        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 10_000, NetworkSentBytes = 1_000 };
        using var tracker = Create(network);
        Tick(tracker);
        Assert.True(double.IsNaN(Find(tracker, 100).Extended!.NetworkReceiveRate));
        Assert.True(tracker.HasNetworkMetrics);

        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 30_000, NetworkSentBytes = 2_000 };
        Advance(tracker, 2);
        Assert.Equal(10_000, Find(tracker, 100).Extended!.NetworkReceiveRate);
        Assert.Equal(500, Find(tracker, 100).Extended!.NetworkSendRate);
        // Not listed by the source: no traffic.
        Assert.Equal(0, Find(tracker, 200).Extended!.NetworkReceiveRate);

        // The pid is reused by a new process: its counter starts over, no rate from the old one's bytes.
        _source.Processes.RemoveAt(0);
        _source.Add(100, 2, "new");
        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 50_000 };
        Advance(tracker, 2);
        Assert.True(double.IsNaN(Find(tracker, 100).Extended!.NetworkReceiveRate));
    }

    [Fact]
    public void A_failed_network_read_is_unavailable_and_the_next_rate_does_not_span_the_gap()
    {
        _source.Add(100, 1, "p");
        var network = new FakeMetricSource(ProcessFields.Network);
        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 0 };
        using var tracker = Create(network);
        Tick(tracker);

        network.Fail = true;
        Advance(tracker, 1);
        Assert.False(tracker.Latest.Has(Find(tracker), ProcessFields.Network));
        Assert.True(double.IsNaN(Find(tracker).Extended!.NetworkReceiveRate));

        network.Fail = false;
        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 2_000 };
        Advance(tracker, 1);
        Assert.True(double.IsNaN(Find(tracker).Extended!.NetworkReceiveRate));

        network.Values[100] = new ProcessMetrics { NetworkReceivedBytes = 3_000 };
        Advance(tracker, 1);
        Assert.Equal(1_000, Find(tracker).Extended!.NetworkReceiveRate);
    }

    [Fact]
    public void Expensive_fields_are_offered_only_while_enabled()
    {
        var options = new FakeOptions { ExpensiveFields = ProcessFields.GuiObjects };
        var index = _source.Add(100, 1, "p");
        _source.Update(index, c => c with { GdiObjects = 5 });
        using var tracker = new ProcessTracker(_source, 8, _time, options: options) { Interval = TimeSpan.FromSeconds(1) };
        Tick(tracker);
        Assert.Equal(ProcessFields.None, tracker.Latest.Fields & ProcessFields.GuiObjects);
        Assert.Equal(0, Find(tracker).Extended!.GdiObjects);

        options.EnabledExpensiveFields = ProcessFields.GuiObjects;
        Advance(tracker, 1);
        Assert.Equal(ProcessFields.GuiObjects, tracker.Latest.Fields & ProcessFields.GuiObjects);
        Assert.Equal(5, Find(tracker).Extended!.GdiObjects);
    }

    [Fact]
    public void A_source_that_implements_the_options_itself_is_used()
    {
        var source = new OptionsSource { SupportedFields = FakeProcessSource.AllFields | ProcessFields.GuiObjects };
        source.Add(100, 1, "p");
        using var tracker = new ProcessTracker(source, 8, _time);
        TrackerDriver.Tick(tracker, _time);
        Assert.Equal(ProcessFields.None, tracker.Latest.Fields & ProcessFields.GuiObjects);
    }

    [Fact]
    public void Only_changed_processes_get_new_records()
    {
        var busy = _source.Add(100, 1, "busy", cpuTicks: 0);
        _source.Add(200, 1, "idle", cpuTicks: 0);
        using var tracker = Create();
        Tick(tracker);
        Advance(tracker, 1);
        var before = tracker.Latest.Processes;

        _source.Update(busy, c => c with { CpuTimeTicks = c.CpuTimeTicks + (Second / 10) });
        Advance(tracker, 1);
        var after = tracker.Latest.Processes;

        Assert.NotSame(before[0], after[0]);
        Assert.NotSame(before[0].Extended, after[0].Extended);
        Assert.Same(before[1], after[1]);
        Assert.Same(before[1].Extended, after[1].Extended);
    }

    private ProcessTracker Create(params IProcessMetricSource[] metrics) =>
        new(_source, 8, _time, metrics) { Interval = TimeSpan.FromSeconds(1) };

    private void Tick(ProcessTracker tracker) => TrackerDriver.Tick(tracker, _time);

    private void Advance(ProcessTracker tracker, double seconds)
    {
        _time.AdvanceSeconds(seconds);
        Tick(tracker);
    }

    private static ProcessInfo Find(ProcessTracker tracker, int pid = 100) =>
        tracker.Latest.Processes.Single(p => p.ProcessId == pid);

    private sealed class FakeMetricSource(ProcessFields fields) : IProcessMetricSource
    {
        public Dictionary<int, ProcessMetrics> Values { get; } = [];

        public bool Fail { get; set; }

        public bool Throw { get; set; }

        public bool AbsentMeansUnknown { get; set; }

        public int Reads { get; private set; }

        public ProcessFields Fields => fields;

        public bool Read(Dictionary<int, ProcessMetrics> metrics)
        {
            Reads++;
            if (Throw)
            {
                throw new InvalidOperationException("broken");
            }

            metrics.Clear();
            if (Fail)
            {
                return false;
            }

            foreach (var (pid, value) in Values)
            {
                metrics[pid] = value;
            }

            return true;
        }
    }

    private sealed class FakeOptions : IProcessSourceOptions
    {
        public ProcessFields ExpensiveFields { get; set; }

        public ProcessFields EnabledExpensiveFields { get; set; }
    }

    private sealed class OptionsSource : IProcessSource, IProcessSourceOptions
    {
        private readonly FakeProcessSource _inner = new();

        public ProcessFields SupportedFields { get; set; }

        public ProcessFields ExpensiveFields => ProcessFields.GuiObjects;

        public ProcessFields EnabledExpensiveFields { get; set; }

        public void Add(int pid, long start, string name) => _inner.Add(pid, start, name);

        public bool Read(List<ProcessCounters> processes) => _inner.Read(processes);

        public bool TryGetDetails(int processId, long startTimeTicks,
            [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out ProcessDetails details) =>
            _inner.TryGetDetails(processId, startTimeTicks, out details);
    }
}
