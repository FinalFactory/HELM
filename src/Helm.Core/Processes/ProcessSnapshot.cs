namespace Helm.Core.Processes;

/// <summary>One process as the UI shows it. Rates are over the last tracker interval.</summary>
/// <param name="ProcessId">Process id.</param>
/// <param name="ParentProcessId">Parent process id, or 0 when unknown.</param>
/// <param name="StartTimeTicks">Start time (UTC ticks); with the pid it identifies the process.</param>
/// <param name="Name">Short name.</param>
/// <param name="ExecutablePath">Executable path, or null.</param>
/// <param name="UserName">Owning user, or null.</param>
/// <param name="GroupKey">
/// Application group: processes with the same key are shown as one row with a count (the mockup's "×4"). Derived from
/// the executable (path when known, else name), case-insensitive on Windows and macOS.
/// </param>
/// <param name="CpuPercent">Share of the whole machine (all logical processors = 100 %), NaN on the first sample.</param>
/// <param name="WorkingSetBytes">Resident memory.</param>
/// <param name="PrivateBytes">Private memory.</param>
/// <param name="ThreadCount">Threads.</param>
/// <param name="HandleCount">Handles or file descriptors.</param>
/// <param name="IoReadRate">Bytes per second read, NaN when unknown.</param>
/// <param name="IoWriteRate">Bytes per second written, NaN when unknown.</param>
/// <param name="CommandLine">Command line, or null when not accessible (other users' processes without elevation).</param>
/// <param name="Unavailable">
/// Fields the platform supports in general (<see cref="ProcessSnapshot.Fields"/>) but could not read for this process
/// (for example another user's memory on macOS without root). Their values here are 0 or NaN and must be shown as
/// unavailable and left out of sums and rankings; see <see cref="Has"/>.
/// </param>
public sealed record ProcessInfo(
    int ProcessId,
    int ParentProcessId,
    long StartTimeTicks,
    string Name,
    string? ExecutablePath,
    string? UserName,
    string GroupKey,
    double CpuPercent,
    ulong WorkingSetBytes,
    ulong PrivateBytes,
    int ThreadCount,
    int HandleCount,
    double IoReadRate,
    double IoWriteRate,
    string? CommandLine = null,
    ProcessFields Unavailable = ProcessFields.None,
    ProcessExtendedInfo? Extended = null)
{
    /// <summary>
    /// Whether <paramref name="field"/> was read for this process. Combine with <see cref="ProcessSnapshot.Fields"/>
    /// (<see cref="ProcessSnapshot.Has"/>), which says whether the platform reads it at all.
    /// </summary>
    public bool Has(ProcessFields field) => (Unavailable & field) == 0;
}

/// <summary>
/// The Task-Manager-level values of a process (appended 2026-10-11). Rates are over the last tracker interval and NaN
/// on the first sample; a value is meaningful only when <see cref="ProcessInfo.Has"/> and
/// <see cref="ProcessSnapshot.Has"/> say so for its field.
/// </summary>
public sealed record ProcessExtendedInfo
{
    /// <summary>Total CPU time used since the process started.</summary>
    public TimeSpan CpuTime { get; init; }

    public ulong PeakWorkingSetBytes { get; init; }

    /// <summary>Change of private memory since the previous process sample, in bytes (negative = shrinking).</summary>
    public long PrivateBytesDelta { get; init; }

    /// <summary>Change of the working set since the previous process sample, in bytes.</summary>
    public long WorkingSetDelta { get; init; }

    public double PageFaultRate { get; init; } = double.NaN;
    public ulong CommitBytes { get; init; }
    public ulong PagedPoolBytes { get; init; }
    public ulong NonPagedPoolBytes { get; init; }
    public int BasePriority { get; init; }
    public int SessionId { get; init; }
    public double IoOtherRate { get; init; } = double.NaN;
    public double IoReadOperationRate { get; init; } = double.NaN;
    public double IoWriteOperationRate { get; init; } = double.NaN;
    public double IoOtherOperationRate { get; init; } = double.NaN;
    public ProcessStatus Status { get; init; }
    public int GdiObjects { get; init; }
    public int UserObjects { get; init; }
    public double GpuPercent { get; init; } = double.NaN;
    public string? GpuEngine { get; init; }
    public ulong GpuDedicatedBytes { get; init; }
    public ulong GpuSharedBytes { get; init; }
    public double NetworkReceiveRate { get; init; } = double.NaN;
    public double NetworkSendRate { get; init; } = double.NaN;
    public bool? IsElevated { get; init; }
    public ProcessArchitecture Architecture { get; init; }
    public string? Description { get; init; }

    // Cumulative since the process started (Task Manager's Details columns), appended 2026-10-11. Meaningful under the
    // same field flags as their rates: IoBytes, IoOther, IoOperations, PageFaults.

    public ulong IoReadBytesTotal { get; init; }
    public ulong IoWriteBytesTotal { get; init; }
    public ulong IoOtherBytesTotal { get; init; }
    public ulong IoReadOperationsTotal { get; init; }
    public ulong IoWriteOperationsTotal { get; init; }
    public ulong IoOtherOperationsTotal { get; init; }
    public ulong PageFaultsTotal { get; init; }

    /// <summary>The user of the process's login session (<see cref="ProcessDetails.SessionUserName"/>), or null.</summary>
    public string? SessionUserName { get; init; }

    /// <summary>The service(s) or unit the process belongs to (<see cref="ProcessDetails.Services"/>), or null.</summary>
    public string? Services { get; init; }
}

/// <summary>Immutable list of all processes at one moment. Safe to share across threads.</summary>
public sealed class ProcessSnapshot
{
    public static ProcessSnapshot Empty { get; } = new(DateTimeOffset.MinValue, ProcessFields.None, []);

    /// <summary>Processes by pid (the first one when a list repeats a pid), built on first use.</summary>
    private Dictionary<int, ProcessInfo>? _byId;

    public ProcessSnapshot(DateTimeOffset time, ProcessFields fields, IReadOnlyList<ProcessInfo> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        Time = time;
        Fields = fields;
        Processes = processes;
        var threads = 0;
        foreach (var process in processes)
        {
            // Processes whose thread count could not be read add nothing (their 0 is not a count).
            threads += process.ThreadCount;
        }

        ThreadCount = threads;
    }

    public DateTimeOffset Time { get; }

    /// <summary>Which fields are real on this platform; others are 0 or NaN and must be shown as unavailable.</summary>
    public ProcessFields Fields { get; }

    public IReadOnlyList<ProcessInfo> Processes { get; }

    /// <summary>Threads of all processes whose thread count could be read.</summary>
    public int ThreadCount { get; }

    /// <summary>Whether <paramref name="field"/> of <paramref name="process"/> is real: the platform reads it and it was readable.</summary>
    public bool Has(ProcessInfo process, ProcessFields field)
    {
        ArgumentNullException.ThrowIfNull(process);
        return (Fields & field) == field && process.Has(field);
    }

    /// <summary>The process with <paramref name="processId"/>, or null.</summary>
    public ProcessInfo? Find(int processId) =>
        LazyInitializer.EnsureInitialized(ref _byId, IndexById).GetValueOrDefault(processId);

    /// <summary>
    /// The parent of <paramref name="process"/> in this list, or null: not reported, exited, or a reused pid. A
    /// "parent" that started after its child (when start times are known) is another process that got the pid of the
    /// exited real parent.
    /// </summary>
    public ProcessInfo? ParentOf(ProcessInfo process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if ((Fields & ProcessFields.ParentProcessId) == 0 || process.ParentProcessId == process.ProcessId ||
            Find(process.ParentProcessId) is not { } parent)
        {
            return null;
        }

        return (Fields & ProcessFields.StartTime) != 0 && parent.StartTimeTicks > process.StartTimeTicks ? null : parent;
    }

    private Dictionary<int, ProcessInfo> IndexById()
    {
        var byId = new Dictionary<int, ProcessInfo>(Processes.Count);
        foreach (var process in Processes)
        {
            byId.TryAdd(process.ProcessId, process);
        }

        return byId;
    }
}
