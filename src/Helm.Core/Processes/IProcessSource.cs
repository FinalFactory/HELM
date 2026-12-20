using System.Diagnostics.CodeAnalysis;

namespace Helm.Core.Processes;

/// <summary>
/// Raw per-process counters, read by the platform. Like the CPU source, the platform only reads cumulative counters;
/// the Core process tracker computes CPU share and I/O rates, so every OS shows the same numbers.
/// </summary>
/// <remarks>
/// Called only from the sampling thread. <see cref="Read"/> must not allocate per process in steady state: reuse the
/// list's capacity and cache names by (pid, start time).
/// </remarks>
public interface IProcessSource
{
    /// <summary>Which <see cref="ProcessCounters"/> fields this platform fills.</summary>
    ProcessFields SupportedFields { get; }

    /// <summary>Replaces the content of <paramref name="processes"/> with one entry per running process.</summary>
    /// <returns>False when nothing could be read.</returns>
    bool Read(List<ProcessCounters> processes);

    /// <summary>
    /// Static facts for a process seen for the first time (name, path, user, command line). May allocate; called once
    /// per new process.
    /// </summary>
    /// <returns>
    /// True with full details. False with a non-null <paramref name="details"/> (usually only the name) when the rest
    /// is not accessible without elevation: do not ask again. False with null when the process is unknown or gone.
    /// </returns>
    bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details);
}

/// <summary>Cumulative counters of one process at one moment.</summary>
public struct ProcessCounters
{
    public int ProcessId;
    public int ParentProcessId;

    /// <summary>Start time in UTC <see cref="DateTime"/> ticks; together with the pid it identifies a process (pids are reused).</summary>
    public long StartTimeTicks;

    /// <summary>User plus kernel CPU time in <see cref="TimeSpan"/> ticks, summed over all threads.</summary>
    public ulong CpuTimeTicks;

    /// <summary>Resident memory (working set / RSS) in bytes.</summary>
    public ulong WorkingSetBytes;

    /// <summary>
    /// Private resident memory in bytes: Windows private working set (Task Manager's "Memory"), Linux RSS minus shared,
    /// macOS physical footprint. Committed private memory is <see cref="CommitBytes"/>.
    /// </summary>
    public ulong PrivateBytes;

    public int ThreadCount;

    /// <summary>Open handles (Windows) or file descriptors (Unix, when readable).</summary>
    public int HandleCount;

    /// <summary>Cumulative bytes read by the process (all I/O on Windows, storage I/O on Linux).</summary>
    public ulong IoReadBytes;

    public ulong IoWriteBytes;

    /// <summary>
    /// Fields the source could not read for this particular process (for example another user's I/O counters without
    /// root). Their values are meaningless and the tracker reports them as unavailable, not as zero. Default: none.
    /// </summary>
    public ProcessFields Missing;

    // ---- Appended 2026-10-11 for the Task-Manager-level columns. Each is valid only when its ProcessFields flag is
    // in SupportedFields and not in Missing.

    /// <summary>Largest resident memory the process ever had (Windows peak working set, Linux VmHWM), in bytes.</summary>
    public ulong PeakWorkingSetBytes;

    /// <summary>Cumulative page faults (Windows: all; Unix: minor + major).</summary>
    public ulong PageFaults;

    /// <summary>Commit charge (Windows pagefile-backed private commit; Unix: virtual size), in bytes.</summary>
    public ulong CommitBytes;

    /// <summary>Kernel paged pool charged to the process (Windows only), in bytes.</summary>
    public ulong PagedPoolBytes;

    /// <summary>Kernel non-paged pool charged to the process (Windows only), in bytes.</summary>
    public ulong NonPagedPoolBytes;

    /// <summary>Scheduling base priority as the OS reports it (Windows 0–31, Unix nice -20..19).</summary>
    public int BasePriority;

    /// <summary>OS session id (Windows terminal session, Unix session id).</summary>
    public int SessionId;

    /// <summary>Cumulative bytes of I/O that is neither read nor write (Windows: device control and others).</summary>
    public ulong IoOtherBytes;

    public ulong IoReadOperations;
    public ulong IoWriteOperations;
    public ulong IoOtherOperations;

    /// <summary>Running, suspended (all threads suspended / stopped by a signal) or a zombie.</summary>
    public ProcessStatus Status;

    /// <summary>GDI objects (Windows only; read only while the column is shown: costs an OpenProcess per process).</summary>
    public int GdiObjects;

    /// <summary>USER objects (Windows only; same cost note as <see cref="GdiObjects"/>).</summary>
    public int UserObjects;
}

public enum ProcessStatus : byte
{
    Running,

    /// <summary>Every thread suspended (Windows) or stopped by a signal (Unix 'T').</summary>
    Suspended,

    /// <summary>Exited but not yet reaped by its parent (Unix 'Z').</summary>
    Zombie,
}

[Flags]
public enum ProcessFields
{
    None = 0,
    ParentProcessId = 1 << 0,
    StartTime = 1 << 1,
    CpuTime = 1 << 2,
    WorkingSet = 1 << 3,
    PrivateBytes = 1 << 4,
    ThreadCount = 1 << 5,
    HandleCount = 1 << 6,
    IoBytes = 1 << 7,

    // Appended 2026-10-11.
    PeakWorkingSet = 1 << 8,
    PageFaults = 1 << 9,
    CommitBytes = 1 << 10,
    PoolBytes = 1 << 11,
    BasePriority = 1 << 12,
    SessionId = 1 << 13,
    IoOther = 1 << 14,
    IoOperations = 1 << 15,
    Status = 1 << 16,
    GuiObjects = 1 << 17,

    /// <summary>Filled from an <see cref="IProcessMetricSource"/> (per-process GPU), not from <see cref="IProcessSource"/>.</summary>
    Gpu = 1 << 18,

    /// <summary>Filled from an <see cref="IProcessMetricSource"/> (per-process network traffic).</summary>
    Network = 1 << 19,
}

/// <param name="Name">Short name as the OS lists it ("chrome", "explorer.exe").</param>
/// <param name="ExecutablePath">Full path of the executable, or null when not accessible.</param>
/// <param name="CommandLine">Command line, or null when not accessible.</param>
/// <param name="UserName">Owning user, or null when not accessible.</param>
/// <param name="IsElevated">Runs with administrator/root rights, or null when unknown.</param>
/// <param name="Architecture">Instruction set of the process (32-bit on 64-bit Windows shows as X86).</param>
/// <param name="Description">File description from the executable's version resource (Windows), or null.</param>
/// <param name="SessionUserName">
/// The user of the login session the process belongs to, which can differ from <paramref name="UserName"/> (who it
/// runs as): Linux <c>loginuid</c> (kept across <c>sudo</c> and <c>su</c>; unset for services), Windows the user
/// signed in to its terminal session (none for session 0). Null when unknown or when the process has no login session.
/// Appended 2026-11-27.
/// </param>
/// <param name="Services">
/// The service(s) the process belongs to: Windows services hosted in it ("Dnscache, nsi" for a shared svchost), the
/// systemd unit on Linux ("sshd.service", "session-2.scope"). Null when none or unknown. Appended 2026-11-27.
/// </param>
public sealed record ProcessDetails(string Name, string? ExecutablePath, string? CommandLine, string? UserName,
    bool? IsElevated = null, ProcessArchitecture Architecture = ProcessArchitecture.Unknown, string? Description = null,
    string? SessionUserName = null, string? Services = null);

public enum ProcessArchitecture : byte
{
    Unknown,
    X86,
    X64,
    Arm,
    Arm64,
}

/// <summary>
/// Per-process values that come from somewhere else than the process list: per-process GPU use (Windows GPU
/// counters, Linux DRM fdinfo, NVML) and per-process network traffic (Windows ETW when elevated, Linux socket
/// diagnostics). The tracker merges them by process id. Optional platform feature; called from the sampling thread.
/// </summary>
public interface IProcessMetricSource
{
    /// <summary>Which <see cref="ProcessMetrics"/> fields this source fills: <see cref="ProcessFields.Gpu"/> and/or <see cref="ProcessFields.Network"/>.</summary>
    ProcessFields Fields { get; }

    /// <summary>Replaces the content of <paramref name="metrics"/>, keyed by process id. Allocation-free in steady state.</summary>
    bool Read(Dictionary<int, ProcessMetrics> metrics);

    /// <summary>
    /// What a process this source does not list means. False (default): the source sees every process, so an absent
    /// one uses none (0 %, 0 bytes). True: the source cannot see some processes (another user's without root, another
    /// network namespace), so an absent one is unknown and the tracker reports it as unavailable (NaN), not as 0.
    /// Appended 2026-10-11.
    /// </summary>
    bool AbsentMeansUnknown => false;
}

/// <summary>Per-process values from an <see cref="IProcessMetricSource"/>. Unfilled values are NaN or 0.</summary>
public struct ProcessMetrics
{
    /// <summary>
    /// GPU use, 0–100 % of the busiest engine of the busiest GPU (like Task Manager's GPU column); NaN when the
    /// source lists the process (for its memory, say) but does not know its use yet (no baseline, engines not read).
    /// </summary>
    public double GpuPercent;

    /// <summary>The engine type of that busiest engine ("3D", "Copy", "VideoDecode"), or null.</summary>
    public string? GpuEngine;

    public ulong GpuDedicatedBytes;
    public ulong GpuSharedBytes;

    /// <summary>Cumulative bytes received over the network (all of the process's sockets).</summary>
    public ulong NetworkReceivedBytes;

    /// <summary>Cumulative bytes sent over the network.</summary>
    public ulong NetworkSentBytes;
}

/// <summary>Actions on processes. Optional platform feature; every call may fail for permissions.</summary>
public interface IProcessControl
{
    /// <summary>Ends the process. <paramref name="startTimeTicks"/> guards against a reused pid.</summary>
    bool TryTerminate(int processId, long startTimeTicks, out string? failure);

    bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure);
}

public enum ProcessPriority : byte
{
    Idle,
    BelowNormal,
    Normal,
    AboveNormal,
    High,
}

/// <summary>
/// Optional companion of <see cref="IProcessSource"/>: per-process fields that cost real time to read (Windows GUI
/// objects need an OpenProcess per process) stay off until something shows them. The runtime switches them from the
/// visible process columns.
/// </summary>
public interface IProcessSourceOptions
{
    /// <summary>Fields this source reads only when enabled.</summary>
    ProcessFields ExpensiveFields { get; }

    /// <summary>The expensive fields to read from now on (a subset of <see cref="ExpensiveFields"/>). Thread-safe.</summary>
    ProcessFields EnabledExpensiveFields { get; set; }
}
