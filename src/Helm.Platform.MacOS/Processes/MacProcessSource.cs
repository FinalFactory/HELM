using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Helm.Core.Processes;

namespace Helm.Platform.MacOS.Processes;

/// <summary>
/// Raw per-process counters from libproc: <c>proc_listpids(PROC_ALL_PIDS)</c> into a reused buffer, then per process
/// <c>proc_pidinfo(PROC_PIDTASKALLINFO)</c> (parent, start time, CPU time, resident size, threads) and
/// <c>proc_pid_rusage(RUSAGE_INFO_V2)</c> (physical footprint as private bytes, disk I/O bytes). A tick allocates
/// nothing: every struct lives on the stack.
/// </summary>
/// <remarks>
/// <para>
/// Without root, XNU answers both calls only for the caller's own processes. Other users' processes are still listed
/// with parent and start time from <c>sysctl(KERN_PROC_PID)</c>, which has no such check; their other counters are
/// marked in <see cref="ProcessCounters.Missing"/>. Their command lines are not requested either
/// (<c>KERN_PROCARGS2</c> has the same check); readable ones go through one reused <c>KERN_ARGMAX</c> buffer
/// (<see cref="ProcArgsBuffer"/>).
/// </para>
/// <para>
/// Private bytes are <c>ri_phys_footprint</c>, the figure Activity Monitor shows as "Memory" (dirty private,
/// compressed and IOKit-mapped memory charged to the process). Handle counts are not supported: <c>pbi_nfiles</c>
/// is the size of the descriptor table, not the number of open files, and counting them needs a
/// <c>PROC_PIDLISTFDS</c> call per process.
/// </para>
/// Compiles and is layout-tested; untested on macOS (no Mac available).
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacProcessSource : IProcessSource
{
    private readonly MachTime _machTime;
    private readonly Dictionary<uint, string> _users = [];
    private readonly ProcArgsBuffer _arguments = new(MacProcessInfo.GetArgumentMax());
    private readonly uint _effectiveUserId = LibProc.GetEffectiveUserId();
    private int[] _processIds = new int[2048];

    public MacProcessSource()
    {
        MachTimebaseInfo timebase;
        if (LibProc.MachTimebaseInfo(&timebase) != 0 || timebase.Numer == 0 || timebase.Denom == 0)
        {
            throw new InvalidOperationException("mach_timebase_info failed.");
        }

        _machTime = new MachTime(timebase.Numer, timebase.Denom);
    }

    /// <remarks>
    /// Task-Manager-level fields: page faults (<c>pti_faults</c>), commit as the virtual size (<c>pti_virtual_size</c>,
    /// which on macOS includes the shared region, so it is large for every process), the nice value as base priority
    /// (<c>pbi_nice</c>; also from <c>kinfo_proc</c> for other users' processes) and the state (<c>SSTOP</c> →
    /// suspended, <c>SZOMB</c> → zombie). No peak working set, session id or I/O operation counts: libproc has none.
    /// </remarks>
    public ProcessFields SupportedFields => ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.IoBytes | ProcessFields.PageFaults | ProcessFields.CommitBytes | ProcessFields.BasePriority |
        ProcessFields.Status;

    public bool Read(List<ProcessCounters> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        processes.Clear();
        var count = ListProcessIds();
        for (var i = 0; i < count; i++)
        {
            // pid 0 is kernel_task: readable as root, otherwise only its kinfo_proc.
            var pid = _processIds[i];
            if (pid >= 0 && TryRead(pid, out var counters))
            {
                processes.Add(counters);
            }
        }

        return processes.Count > 0;
    }

    public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details)
    {
        details = null;
        if (processId < 0 || !MacProcessInfo.TryGetStartTime(processId, out var start) || start != startTimeTicks)
        {
            return false;
        }

        string? shortName = null;
        uint uid;
        var taskInfoReadable = MacProcessInfo.TryReadTaskAllInfo(processId, out var all);
        if (taskInfoReadable)
        {
            // pbi_name is set for apps (up to 32 bytes); pbi_comm is cut at 16.
            shortName = MacProcessInfo.FixedString(all.Bsd.Name, ProcBsdInfo.NameLength);
            if (shortName.Length == 0)
            {
                shortName = MacProcessInfo.FixedString(all.Bsd.Comm, ProcBsdInfo.CommLength);
            }

            uid = all.Bsd.Uid;
        }
        else if (MacProcessInfo.TryReadKinfo(processId, out var kinfo))
        {
            shortName = MacProcessInfo.FixedString(kinfo.Comm, KinfoProc.CommLength);
            uid = kinfo.Uid;
        }
        else
        {
            return false;
        }

        var path = MacProcessInfo.GetPath(processId);
        // The executable's file name is complete; the kernel's short names are cut.
        var name = path is not null ? Path.GetFileName(path) : shortName ?? "";
        var commandLine = ProcArgsBuffer.CanRead(taskInfoReadable, _effectiveUserId) && _arguments.Get() is { } buffer
            ? MacProcessInfo.GetCommandLine(processId, buffer)
            : null;
        if (!_users.TryGetValue(uid, out var user))
        {
            user = MacProcessInfo.GetUserName(uid);
            _users[uid] = user;
        }

        // The process may have exited and its pid been reused while the details were read.
        if (!MacProcessInfo.TryGetStartTime(processId, out var after) || after != startTimeTicks)
        {
            return false;
        }

        details = new ProcessDetails(name.Length > 0 ? name : shortName ?? "", path, commandLine, user);
        return true;
    }

    private bool TryRead(int pid, out ProcessCounters counters)
    {
        counters = default;
        counters.ProcessId = pid;
        if (MacProcessInfo.TryReadTaskAllInfo(pid, out var all))
        {
            counters.ParentProcessId = (int)all.Bsd.ParentPid;
            counters.StartTimeTicks = ProcessStartTime.FromTimeval(all.Bsd.StartSeconds, all.Bsd.StartMicroseconds);
            counters.CpuTimeTicks = _machTime.ToTimeSpanTicks(all.Task.TotalUser + all.Task.TotalSystem);
            counters.WorkingSetBytes = all.Task.ResidentSize;
            counters.ThreadCount = all.Task.ThreadCount;
            counters.PageFaults = all.Task.Faults > 0 ? (ulong)all.Task.Faults : 0;
            counters.CommitBytes = all.Task.VirtualSize;
            counters.BasePriority = all.Bsd.Nice;
            counters.Status = ProcBsdInfo.ToStatus(all.Bsd.Status);
        }
        else if (MacProcessInfo.TryReadKinfo(pid, out var kinfo))
        {
            // Without root only the caller's own processes answer task info (and zombies have no task at all): the
            // rest is unknown, not zero. kinfo_proc still tells the state and the nice value.
            counters.Missing |= ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.ThreadCount |
                ProcessFields.PageFaults | ProcessFields.CommitBytes;
            counters.ParentProcessId = kinfo.ParentPid;
            counters.StartTimeTicks = ProcessStartTime.FromTimeval((ulong)kinfo.StartSeconds,
                (ulong)kinfo.StartMicroseconds);
            counters.BasePriority = kinfo.Nice;
            counters.Status = ProcBsdInfo.ToStatus(kinfo.Stat);
        }
        else
        {
            // Exited since it was listed.
            return false;
        }

        if (MacProcessInfo.TryReadRusage(pid, out var usage))
        {
            counters.PrivateBytes = usage.PhysicalFootprint;
            counters.IoReadBytes = usage.DiskIoBytesRead;
            counters.IoWriteBytes = usage.DiskIoBytesWritten;
        }
        else
        {
            counters.Missing |= ProcessFields.PrivateBytes | ProcessFields.IoBytes;
        }

        return true;
    }

    /// <summary>Fills the reused pid buffer, growing it when the kernel filled it completely.</summary>
    private int ListProcessIds()
    {
        while (true)
        {
            int bytes;
            fixed (int* buffer = _processIds)
            {
                bytes = LibProc.ProcListPids(LibProc.ProcAllPids, 0, buffer, _processIds.Length * sizeof(int));
            }

            if (bytes <= 0)
            {
                return 0;
            }

            if (bytes < _processIds.Length * sizeof(int))
            {
                return bytes / sizeof(int);
            }

            _processIds = new int[_processIds.Length * 2];
        }
    }
}
