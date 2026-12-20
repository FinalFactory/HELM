using Helm.Core.Sensors.Standard;
using System.Runtime.InteropServices;
using Helm.Core.Sensors;

namespace Helm.Core.Processes;

/// <summary>
/// Turns the raw counters of an <see cref="IProcessSource"/> into <see cref="ProcessSnapshot"/>s: CPU share, I/O
/// rates, the Task-Manager-level values (<see cref="ProcessExtendedInfo"/>), per-process GPU and network use from any
/// number of <see cref="IProcessMetricSource"/>s, cached details and application groups. Every platform shares this
/// math, so the numbers mean the same everywhere.
/// </summary>
/// <remarks>
/// <para>
/// Registered as a sink of the sampler, so it runs on the sampling thread and needs no thread of its own. Each
/// <see cref="OnSample"/> checks whether a read is due (<see cref="Enabled"/> and <see cref="Interval"/>); a tick
/// that does not read allocates nothing.
/// </para>
/// <para>
/// A read allocates the new immutable snapshot and, per process whose values changed, a new <see cref="ProcessInfo"/>
/// (and <see cref="ProcessExtendedInfo"/> when those changed); an idle process keeps its previous records, so a read
/// of mostly idle processes allocates little more than the snapshot's array. Once per new process it allocates its
/// bookkeeping and details. The per-process state is kept across reads and pruned when a process is gone, so steady
/// state does not grow.
/// </para>
/// <para>
/// <b>Metric sources.</b> GPU values merge over every source that fills <see cref="ProcessFields.Gpu"/>: the busiest
/// engine (the highest known percent) and the largest memory figures win. A process a source does not list uses none
/// of it, unless the source says it cannot see every process (<see cref="IProcessMetricSource.AbsentMeansUnknown"/>);
/// a percent no source knows stays NaN, and a process about which no source knows anything is unavailable for
/// <see cref="ProcessFields.Gpu"/>. Network traffic comes from the first source that fills
/// <see cref="ProcessFields.Network"/>; its cumulative bytes become rates through <see cref="CounterRate"/> per process
/// (pid and start time), and a process it does not list counts as zero bytes (or, with
/// <see cref="IProcessMetricSource.AbsentMeansUnknown"/>, as unavailable). A source whose read fails (or throws)
/// makes its fields unavailable for that read.
/// </para>
/// <para>
/// <b>Enabled metric fields.</b> Sources whose fields are all outside <see cref="EnabledMetricFields"/> are not read
/// and their fields are left out of the snapshot (per-process GPU costs a performance-counter query per read on
/// Windows; the runtime reads it only while a GPU column is shown). The first read of a GPU source after such a pause
/// reports no percent: a rate over the whole pause is not current.
/// </para>
/// <para>
/// <b>Expensive fields.</b> Fields of <see cref="IProcessSourceOptions.ExpensiveFields"/> that are not in
/// <see cref="IProcessSourceOptions.EnabledExpensiveFields"/> are left out of <see cref="ProcessSnapshot.Fields"/>:
/// they are not read, so they are not offered.
/// </para>
/// <para>
/// Thread-safety: <see cref="OnSample"/> is called by the sampling thread only. <see cref="Latest"/>,
/// <see cref="Interval"/>, <see cref="Enabled"/> and <see cref="Diagnostic"/> may be used from any thread.
/// <see cref="Updated"/> is raised on the sampling thread after <see cref="Latest"/> was replaced.
/// </para>
/// </remarks>
public sealed class ProcessTracker : ISampleSink, IDisposable
{
    /// <summary>
    /// A read counts as due when this share of <see cref="Interval"/> has passed, so tick jitter does not push it to
    /// the next sampler tick. Same rule as the sampler's <see cref="SensorSamplerOptions.DueTolerance"/>.
    /// </summary>
    private const double DueTolerance = 0.9;

    /// <summary>
    /// How often details are asked for when the source knows nothing about a process (not even its name). Usually a
    /// race with process start or exit; after that the process keeps an empty name instead of costing a lookup on
    /// every read.
    /// </summary>
    private const int MaxDetailAttempts = 3;

    private const ProcessFields MetricFields = ProcessFields.Gpu | ProcessFields.Network;

    private readonly IProcessSource _source;
    private readonly IProcessSourceOptions? _options;
    private readonly MetricSource[] _metrics;
    private readonly MetricSource? _networkMetric;
    private readonly int _logicalProcessorCount;
    private readonly TimeProvider _time;
    private readonly bool _caseInsensitiveGroups;
    private readonly List<ProcessCounters> _counters = [];
    private readonly Dictionary<ProcessKey, Tracked> _tracked = [];

    private ProcessSnapshot _latest = ProcessSnapshot.Empty;
    private long _intervalTicks = TimeSpan.FromSeconds(2).Ticks;
    private volatile int _enabledMetricFields = (int)MetricFields;
    private volatile bool _enabled = true;
    private volatile bool _disposed;
    private string? _diagnostic;

    // Sampling-thread state.
    private bool _hasAttempt;
    private long _lastAttempt;
    private bool _baselineValid;
    private long _lastRead;
    private uint _generation;

    /// <param name="source">The platform's process source. Not owned: the platform services dispose it.</param>
    /// <param name="logicalProcessorCount">
    /// Logical processors of the machine; CPU share is relative to all of them (100 % = every processor busy).
    /// </param>
    /// <param name="timeProvider">Clock for <see cref="Interval"/> and rate math; null uses the system clock.</param>
    /// <param name="metricSources">Per-process GPU and network sources (not owned), merged by process id.</param>
    /// <param name="options">
    /// Switches for the source's expensive fields; null uses <paramref name="source"/> itself when it implements
    /// <see cref="IProcessSourceOptions"/>.
    /// </param>
    public ProcessTracker(IProcessSource source, int logicalProcessorCount, TimeProvider? timeProvider = null,
        IEnumerable<IProcessMetricSource>? metricSources = null, IProcessSourceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(logicalProcessorCount, 1);
        _source = source;
        _options = options ?? source as IProcessSourceOptions;
        _logicalProcessorCount = logicalProcessorCount;
        _time = timeProvider ?? TimeProvider.System;
        _metrics = metricSources is null ? [] : [.. metricSources.Select(static s => new MetricSource(s))];
        _networkMetric = Array.Find(_metrics, static m => (m.Source.Fields & ProcessFields.Network) != 0);

        // Windows and macOS file systems are case-insensitive by default, so "C:\Windows\explorer.exe" and
        // "c:\windows\EXPLORER.EXE" are the same application. On Linux they are not.
        _caseInsensitiveGroups = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    }

    /// <summary>
    /// How often processes are read. A read happens in the first sampler tick after the interval passed, so the
    /// effective period is a multiple of the sampling interval. <see cref="TimeSpan.Zero"/> reads on every tick.
    /// Default 2 s. Thread-safe.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan Interval
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _intervalTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            Interlocked.Exchange(ref _intervalTicks, value.Ticks);
        }
    }

    /// <summary>
    /// Whether processes are read at all. While false, <see cref="OnSample"/> costs nothing and <see cref="Latest"/>
    /// keeps the last list. After re-enabling, the first read has no rates (NaN): a rate over the whole pause would
    /// be shown as if it were current. Default true. Thread-safe.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>
    /// Which metric fields (<see cref="ProcessFields.Gpu"/>, <see cref="ProcessFields.Network"/>) are read from the
    /// metric sources (see the remarks). Default both. Thread-safe; takes effect at the next read.
    /// </summary>
    public ProcessFields EnabledMetricFields
    {
        get => (ProcessFields)_enabledMetricFields;
        set => _enabledMetricFields = (int)(value & MetricFields);
    }

    /// <summary>The newest process list; <see cref="ProcessSnapshot.Empty"/> until the first read. Thread-safe.</summary>
    public ProcessSnapshot Latest => Volatile.Read(ref _latest);

    /// <summary>Whether a metric source delivers per-process network traffic (<see cref="ProcessFields.Network"/>).</summary>
    public bool HasNetworkMetrics => _networkMetric is not null;

    /// <summary>The last failure of a metric source (it threw), or null. Thread-safe.</summary>
    public string? Diagnostic => Volatile.Read(ref _diagnostic);

    /// <summary>Raised on the sampling thread after <see cref="Latest"/> was replaced.</summary>
    public event Action? Updated;

    /// <summary>Reads processes when <see cref="Enabled"/> and <see cref="Interval"/> say so. Sampling thread only.</summary>
    public void OnSample(in SampleFrame frame)
    {
        if (_disposed)
        {
            return;
        }

        if (!_enabled)
        {
            _baselineValid = false;
            _hasAttempt = false;
            return;
        }

        var now = _time.GetTimestamp();
        if (_hasAttempt && _time.GetElapsedTime(_lastAttempt, now) < Interval * DueTolerance)
        {
            return;
        }

        _hasAttempt = true;
        _lastAttempt = now;
        if (Read(now, frame.Time))
        {
            Updated?.Invoke();
        }
    }

    /// <summary>
    /// Stops reading. The source is not owned and stays alive. Does not wait for a read in progress; a later
    /// <see cref="OnSample"/> does nothing.
    /// </summary>
    public void Dispose() => _disposed = true;

    /// <summary>
    /// The application a process belongs to: its executable path when known, else its name. Upper-cased (invariant)
    /// where the file system is case-insensitive, so both spellings fall into one group.
    /// </summary>
    internal static string GroupKeyOf(string name, string? executablePath, bool caseInsensitive)
    {
        var basis = string.IsNullOrEmpty(executablePath) ? name : executablePath;
        return caseInsensitive ? basis.ToUpperInvariant() : basis;
    }

    private bool Read(long now, DateTimeOffset time)
    {
        if (!_source.Read(_counters))
        {
            // Keep the previous list and baseline: the next successful read computes rates over the real elapsed
            // time, which is still correct.
            return false;
        }

        var reset = !_baselineValid;
        var elapsed = reset ? TimeSpan.Zero : _time.GetElapsedTime(_lastRead, now);
        _baselineValid = true;
        _lastRead = now;
        var generation = ++_generation;

        var enabledMetrics = EnabledMetricFields;
        var fields = SnapshotFields(enabledMetrics);
        var read = new ReadContext(fields, ReadMetrics(enabledMetrics) & fields, elapsed, reset);

        var processes = new ProcessInfo[_counters.Count];
        var count = 0;
        foreach (var counters in _counters)
        {
            ref var tracked = ref CollectionsMarshal.GetValueRefOrAddDefault(_tracked,
                new ProcessKey(counters.ProcessId, counters.StartTimeTicks), out var exists);
            if (!exists)
            {
                tracked = new Tracked();
            }
            else if (tracked!.Generation == generation)
            {
                // The source listed the same process twice; its second entry would show a zero delta.
                continue;
            }

            var entry = tracked!;
            entry.Generation = generation;
            if (!entry.HasDetails && entry.DetailAttempts < MaxDetailAttempts)
            {
                FetchDetails(entry, counters);
            }

            if (entry.GroupKey.Length == 0)
            {
                // Nothing known yet: a group of its own, so unknown processes are not lumped into one row.
                entry.GroupKey = string.Create(CultureInfo.InvariantCulture,
                    $"\0{counters.ProcessId}:{counters.StartTimeTicks}");
            }

            processes[count++] = Build(entry, counters, read);
        }

        // Removing during enumeration is allowed for Dictionary since .NET Core 3.0 and allocates nothing.
        foreach (var pair in _tracked)
        {
            if (pair.Value.Generation != generation)
            {
                _tracked.Remove(pair.Key);
            }
        }

        if (count != processes.Length)
        {
            Array.Resize(ref processes, count);
        }

        Volatile.Write(ref _latest, new ProcessSnapshot(time, fields, processes));
        return true;
    }

    /// <summary>
    /// The fields of this read: what the source supports, without expensive fields that are switched off, plus what
    /// the enabled metric sources fill.
    /// </summary>
    private ProcessFields SnapshotFields(ProcessFields enabledMetrics)
    {
        var fields = _source.SupportedFields & ~MetricFields;
        if (_options is { } options)
        {
            // Not read now, so not offered: a column of zeros would look like data.
            fields &= ~(options.ExpensiveFields & ~options.EnabledExpensiveFields);
        }

        foreach (var metric in _metrics)
        {
            fields |= metric.Source.Fields & enabledMetrics;
        }

        return fields;
    }

    /// <summary>Reads every enabled metric source; returns the metric fields no source could deliver this time.</summary>
    private ProcessFields ReadMetrics(ProcessFields enabledMetrics)
    {
        var gpuWanted = false;
        var gpuRead = false;
        foreach (var metric in _metrics)
        {
            metric.Ok = false;
            if ((metric.Source.Fields & enabledMetrics) == 0)
            {
                metric.Values.Clear();
                metric.Paused = true;
                continue;
            }

            metric.PercentUnknown = metric.Paused;
            metric.Paused = false;
            try
            {
                metric.Ok = metric.Source.Read(metric.Values);
            }
#pragma warning disable CA1031 // A failing optional source costs its columns, never the process list.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Volatile.Write(ref _diagnostic,
                    $"Per-process metrics ({metric.Source.GetType().Name}) failed: {ex.GetType().Name}: {ex.Message}");
            }

            if (!metric.Ok)
            {
                metric.Values.Clear();
            }

            metric.AbsentMeansUnknown = metric.Source.AbsentMeansUnknown;
            if ((metric.Source.Fields & enabledMetrics & ProcessFields.Gpu) != 0)
            {
                gpuWanted = true;
                gpuRead |= metric.Ok;
            }
        }

        var missing = ProcessFields.None;
        if (gpuWanted && !gpuRead)
        {
            missing |= ProcessFields.Gpu;
        }

        if (_networkMetric is { Ok: false })
        {
            missing |= ProcessFields.Network;
        }

        return missing;
    }

    /// <summary>One process of this read: rates, deltas, merged metrics, and the previous records when nothing changed.</summary>
    private ProcessInfo Build(Tracked entry, in ProcessCounters counters, in ReadContext read)
    {
        var fields = read.Fields;
        var elapsed = read.Elapsed;
        var reset = read.Reset;

        // Unread fields of this one process: reported as unavailable, and their meaningless values as 0 / NaN. Metric
        // fields come from the metric sources, never from the process source's Missing.
        var unavailable = ((counters.Missing & ~MetricFields) | read.MetricsMissing) & fields;
        var gpu = default(GpuMerge);
        if ((fields & ~unavailable & ProcessFields.Gpu) != 0)
        {
            gpu = MergeGpu(counters.ProcessId);
            if (!gpu.Known)
            {
                unavailable |= ProcessFields.Gpu;
            }
        }

        if ((fields & ~unavailable & ProcessFields.Network) != 0 && _networkMetric!.AbsentMeansUnknown &&
            !_networkMetric.Values.ContainsKey(counters.ProcessId))
        {
            // The source cannot see this process (another user's, another network namespace): unknown, not 0.
            unavailable |= ProcessFields.Network;
        }

        var readable = fields & ~unavailable;

        var cpu = double.NaN;
        if ((readable & ProcessFields.CpuTime) != 0)
        {
            if (entry.HasCpu && !reset)
            {
                cpu = CpuMath.ProcessShare(entry.CpuTimeTicks, counters.CpuTimeTicks, elapsed, _logicalProcessorCount);
            }

            entry.CpuTimeTicks = counters.CpuTimeTicks;
            entry.HasCpu = true;
        }
        else
        {
            // A share across a read that missed the counter would cover two intervals as if they were one.
            entry.HasCpu = false;
        }

        // A new process has no previous value, so CounterRate reports NaN for it, as it should.
        var ioReadable = (readable & ProcessFields.IoBytes) != 0;
        var ioRead = Rate(ref entry.IoRead, ioReadable, counters.IoReadBytes, elapsed, reset);
        var ioWrite = Rate(ref entry.IoWrite, ioReadable, counters.IoWriteBytes, elapsed, reset);
        var workingSet = (readable & ProcessFields.WorkingSet) != 0 ? counters.WorkingSetBytes : 0;
        var privateBytes = (readable & ProcessFields.PrivateBytes) != 0 ? counters.PrivateBytes : 0;
        var threads = (readable & ProcessFields.ThreadCount) != 0 ? counters.ThreadCount : 0;
        var handles = (readable & ProcessFields.HandleCount) != 0 ? counters.HandleCount : 0;

        var extended = BuildExtended(entry, counters, readable, elapsed, reset, gpu);

        if (entry.Last is { } last && last.ParentProcessId == counters.ParentProcessId &&
            ReferenceEquals(last.Name, entry.Name) && ReferenceEquals(last.ExecutablePath, entry.ExecutablePath) &&
            ReferenceEquals(last.UserName, entry.UserName) && ReferenceEquals(last.GroupKey, entry.GroupKey) &&
            ReferenceEquals(last.CommandLine, entry.CommandLine) && ReferenceEquals(last.Extended, extended) &&
            Same(last.CpuPercent, cpu) && last.WorkingSetBytes == workingSet && last.PrivateBytes == privateBytes &&
            last.ThreadCount == threads && last.HandleCount == handles && Same(last.IoReadRate, ioRead) &&
            Same(last.IoWriteRate, ioWrite) && last.Unavailable == unavailable)
        {
            // An idle process: its previous immutable record says the same, so it is shared instead of copied.
            return last;
        }

        var info = new ProcessInfo(counters.ProcessId, counters.ParentProcessId, counters.StartTimeTicks, entry.Name,
            entry.ExecutablePath, entry.UserName, entry.GroupKey, cpu, workingSet, privateBytes, threads, handles,
            ioRead, ioWrite, entry.CommandLine, unavailable, extended);
        entry.Last = info;
        return info;
    }

    private ProcessExtendedInfo BuildExtended(Tracked entry, in ProcessCounters counters, ProcessFields readable,
        TimeSpan elapsed, bool reset, in GpuMerge gpu)
    {
        var operations = (readable & ProcessFields.IoOperations) != 0;
        var values = new ProcessExtendedValues
        {
            IsElevated = entry.IsElevated,
            Architecture = entry.Architecture,
            Description = entry.Description,
            SessionUserName = entry.SessionUserName,
            Services = entry.Services,
            PageFaultRate = Rate(ref entry.PageFaults, (readable & ProcessFields.PageFaults) != 0, counters.PageFaults,
                elapsed, reset),
            IoOtherRate = Rate(ref entry.IoOther, (readable & ProcessFields.IoOther) != 0, counters.IoOtherBytes,
                elapsed, reset),
            IoReadOperationRate = Rate(ref entry.IoReadOperations, operations, counters.IoReadOperations, elapsed, reset),
            IoWriteOperationRate = Rate(ref entry.IoWriteOperations, operations, counters.IoWriteOperations, elapsed,
                reset),
            IoOtherOperationRate = Rate(ref entry.IoOtherOperations, operations, counters.IoOtherOperations, elapsed,
                reset),
            PrivateBytesDelta = Delta(ref entry.PreviousPrivateBytes, ref entry.HasPrivateBytes,
                (readable & ProcessFields.PrivateBytes) != 0, counters.PrivateBytes, reset),
            WorkingSetDelta = Delta(ref entry.PreviousWorkingSet, ref entry.HasWorkingSet,
                (readable & ProcessFields.WorkingSet) != 0, counters.WorkingSetBytes, reset),
            GpuPercent = double.NaN,
        };

        if ((readable & ProcessFields.CpuTime) != 0)
        {
            values.CpuTime = TimeSpan.FromTicks((long)Math.Min(counters.CpuTimeTicks, (ulong)long.MaxValue));
        }

        // Cumulative counters as Task Manager's Details columns show them, next to the rates above.
        if ((readable & ProcessFields.IoBytes) != 0)
        {
            values.IoReadBytesTotal = counters.IoReadBytes;
            values.IoWriteBytesTotal = counters.IoWriteBytes;
        }

        if ((readable & ProcessFields.IoOther) != 0)
        {
            values.IoOtherBytesTotal = counters.IoOtherBytes;
        }

        if (operations)
        {
            values.IoReadOperationsTotal = counters.IoReadOperations;
            values.IoWriteOperationsTotal = counters.IoWriteOperations;
            values.IoOtherOperationsTotal = counters.IoOtherOperations;
        }

        if ((readable & ProcessFields.PageFaults) != 0)
        {
            values.PageFaultsTotal = counters.PageFaults;
        }

        if ((readable & ProcessFields.PeakWorkingSet) != 0)
        {
            values.PeakWorkingSetBytes = counters.PeakWorkingSetBytes;
        }

        if ((readable & ProcessFields.CommitBytes) != 0)
        {
            values.CommitBytes = counters.CommitBytes;
        }

        if ((readable & ProcessFields.PoolBytes) != 0)
        {
            values.PagedPoolBytes = counters.PagedPoolBytes;
            values.NonPagedPoolBytes = counters.NonPagedPoolBytes;
        }

        if ((readable & ProcessFields.BasePriority) != 0)
        {
            values.BasePriority = counters.BasePriority;
        }

        if ((readable & ProcessFields.SessionId) != 0)
        {
            values.SessionId = counters.SessionId;
        }

        if ((readable & ProcessFields.Status) != 0)
        {
            values.Status = counters.Status;
        }

        if ((readable & ProcessFields.GuiObjects) != 0)
        {
            values.GdiObjects = counters.GdiObjects;
            values.UserObjects = counters.UserObjects;
        }

        if ((readable & ProcessFields.Gpu) != 0)
        {
            values.GpuPercent = gpu.Percent;
            values.GpuEngine = gpu.Engine;
            values.GpuDedicatedBytes = gpu.DedicatedBytes;
            values.GpuSharedBytes = gpu.SharedBytes;
        }

        var networkReadable = (readable & ProcessFields.Network) != 0;
        var traffic = default(ProcessMetrics);
        if (networkReadable)
        {
            // A process the source does not list has had no traffic it could see: a cumulative zero.
            _networkMetric!.Values.TryGetValue(counters.ProcessId, out traffic);
        }

        values.NetworkReceiveRate = Rate(ref entry.NetworkReceived, networkReadable, traffic.NetworkReceivedBytes,
            elapsed, reset);
        values.NetworkSendRate = Rate(ref entry.NetworkSent, networkReadable, traffic.NetworkSentBytes, elapsed, reset);

        if (entry.LastExtended is { } previous && entry.LastExtendedValues.Equals(values))
        {
            return previous;
        }

        entry.LastExtendedValues = values;
        return entry.LastExtended = values.ToInfo();
    }

    /// <summary>
    /// GPU use of one process over all GPU sources that were read: the busiest engine of any source (like Task
    /// Manager's column) and the largest memory figures (sources may cover the same GPU). A process a source does not
    /// list uses none of it, unless absent means unknown there. A percent a source does not know (NaN) makes the
    /// result unknown unless another source knows a higher one.
    /// </summary>
    private GpuMerge MergeGpu(int processId)
    {
        var merge = new GpuMerge { Percent = double.NaN };
        var percentUnknown = false;
        foreach (var metric in _metrics)
        {
            if (!metric.Ok || (metric.Source.Fields & ProcessFields.Gpu) == 0)
            {
                continue;
            }

            if (!metric.Values.TryGetValue(processId, out var gpu))
            {
                if (metric.AbsentMeansUnknown)
                {
                    percentUnknown = true;
                }
                else
                {
                    merge.Offer(0, null);
                }

                continue;
            }

            if (metric.PercentUnknown || !double.IsFinite(gpu.GpuPercent))
            {
                percentUnknown = true;
            }
            else
            {
                merge.Offer(gpu.GpuPercent, gpu.GpuEngine);
            }

            merge.DedicatedBytes = Math.Max(merge.DedicatedBytes, gpu.GpuDedicatedBytes);
            merge.SharedBytes = Math.Max(merge.SharedBytes, gpu.GpuSharedBytes);
        }

        if (percentUnknown && !(merge.Percent > 0))
        {
            merge.Percent = double.NaN;
            merge.Engine = null;
        }

        return merge;
    }

    /// <summary>
    /// A per-second rate through <see cref="CounterRate"/>, or NaN when the counter was not readable. An unreadable
    /// read forgets the previous value: the next rate would otherwise span two intervals as if they were one.
    /// </summary>
    private static double Rate(ref CounterRate rate, bool readable, ulong value, TimeSpan elapsed, bool reset)
    {
        if (!readable)
        {
            rate.Reset();
            return double.NaN;
        }

        return rate.Update(value, elapsed, reset);
    }

    /// <summary>Change since the previous read; 0 on the first read, after a pause and after an unreadable read.</summary>
    private static long Delta(ref ulong previous, ref bool hasPrevious, bool readable, ulong value, bool reset)
    {
        if (!readable)
        {
            hasPrevious = false;
            return 0;
        }

        var delta = hasPrevious && !reset ? (long)value - (long)previous : 0;
        previous = value;
        hasPrevious = true;
        return delta;
    }

    // Bitwise, so NaN equals NaN and 0.0 differs from -0.0.
    private static bool Same(double a, double b) =>
        BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    private void FetchDetails(Tracked entry, in ProcessCounters counters)
    {
        entry.DetailAttempts++;

        // Platforms return partial details (name only) for processes they may not open; that is final, not a
        // reason to ask again. Only "nothing known" is retried.
        _source.TryGetDetails(counters.ProcessId, counters.StartTimeTicks, out var details);
        if (details is null)
        {
            return;
        }

        entry.HasDetails = true;
        entry.Name = details.Name;
        entry.ExecutablePath = details.ExecutablePath;
        entry.UserName = details.UserName;
        entry.CommandLine = string.IsNullOrEmpty(details.CommandLine) ? null : details.CommandLine;
        entry.IsElevated = details.IsElevated;
        entry.Architecture = details.Architecture;
        entry.Description = string.IsNullOrEmpty(details.Description) ? null : details.Description;
        entry.SessionUserName = string.IsNullOrEmpty(details.SessionUserName) ? null : details.SessionUserName;
        entry.Services = string.IsNullOrEmpty(details.Services) ? null : details.Services;
        entry.GroupKey = GroupKeyOf(entry.Name, entry.ExecutablePath, _caseInsensitiveGroups);
    }

    private readonly record struct ProcessKey(int ProcessId, long StartTimeTicks);

    /// <param name="Fields">Fields of this read's snapshot.</param>
    /// <param name="MetricsMissing">Metric fields no source delivered in this read (unavailable for every process).</param>
    /// <param name="Elapsed">Time since the previous read.</param>
    /// <param name="Reset">No baseline: first read, or the first after a pause.</param>
    private readonly record struct ReadContext(ProcessFields Fields, ProcessFields MetricsMissing, TimeSpan Elapsed,
        bool Reset);

    /// <summary>One metric source with its reused map (filled by the source, so steady reads allocate nothing).</summary>
    private sealed class MetricSource(IProcessMetricSource source)
    {
        public IProcessMetricSource Source { get; } = source;

        public Dictionary<int, ProcessMetrics> Values { get; } = [];

        /// <summary>Whether this read delivered values.</summary>
        public bool Ok { get; set; }

        /// <summary><see cref="IProcessMetricSource.AbsentMeansUnknown"/> at this read.</summary>
        public bool AbsentMeansUnknown { get; set; }

        /// <summary>Not read at the previous read (its fields were not enabled).</summary>
        public bool Paused { get; set; }

        /// <summary>The first read after a pause: its GPU percent is a rate over the pause, not current.</summary>
        public bool PercentUnknown { get; set; }
    }

    /// <summary>GPU values of one process merged over the GPU sources.</summary>
    private struct GpuMerge
    {
        public double Percent;
        public string? Engine;
        public ulong DedicatedBytes;
        public ulong SharedBytes;

        /// <summary>Whether any source knows anything about the process: a percent or memory in use.</summary>
        public readonly bool Known => !double.IsNaN(Percent) || DedicatedBytes > 0 || SharedBytes > 0;

        /// <summary>A known percent: the busiest wins; on a tie, one with an engine name.</summary>
        public void Offer(double percent, string? engine)
        {
            if (double.IsNaN(Percent) || percent > Percent || (Engine is null && percent >= Percent))
            {
                Percent = percent;
                Engine = engine;
            }
        }
    }

    /// <summary>What the tracker remembers about one process between reads.</summary>
    private sealed class Tracked
    {
        public string Name = string.Empty;
        public string? ExecutablePath;
        public string? UserName;
        public string? CommandLine;
        public string GroupKey = string.Empty;
        public bool? IsElevated;
        public ProcessArchitecture Architecture;
        public string? Description;
        public string? SessionUserName;
        public string? Services;
        public bool HasDetails;
        public int DetailAttempts;
        public uint Generation;
        public bool HasCpu;
        public ulong CpuTimeTicks;
        public CounterRate IoRead;
        public CounterRate IoWrite;
        public CounterRate IoOther;
        public CounterRate IoReadOperations;
        public CounterRate IoWriteOperations;
        public CounterRate IoOtherOperations;
        public CounterRate PageFaults;
        public CounterRate NetworkReceived;
        public CounterRate NetworkSent;
        public bool HasPrivateBytes;
        public ulong PreviousPrivateBytes;
        public bool HasWorkingSet;
        public ulong PreviousWorkingSet;
        public ProcessInfo? Last;
        public ProcessExtendedInfo? LastExtended;
        public ProcessExtendedValues LastExtendedValues;
    }
}
