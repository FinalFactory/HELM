using System.Diagnostics.CodeAnalysis;
using System.Text;
using Helm.Core.Processes;
using Microsoft.Win32.SafeHandles;

namespace Helm.Platform.Linux.Processes;

/// <summary>
/// Raw per-process counters from procfs: <c>{proc}/&lt;pid&gt;/stat</c> (parent, CPU time, threads, start time),
/// <c>statm</c> (resident and shared pages) and <c>io</c> (storage bytes). Works unprivileged: every process's
/// <c>stat</c> and <c>statm</c> are world-readable; <c>io</c> only for processes the caller may ptrace (its own,
/// unless they are non-dumpable; all with root and <c>CAP_SYS_PTRACE</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Kept-open files.</b> Each process's three files stay open between reads and are re-read from offset 0 with one
/// <c>pread</c>; they are closed when the process is gone. Measured in Docker on a Ryzen 9 9950X3D (1003 processes,
/// 2026-10-10): 9.6 µs per process per tick kept open versus 18.9 µs for <c>openat</c> + <c>pread</c> + <c>close</c>,
/// so about 10 ms instead of 19 ms per tick at 1000 processes. The cost of the reads themselves is the kernel
/// formatting the text (stat 2.8 µs, statm 1.4 µs, io 0.9 µs; <c>status</c> would be 7.6 µs, which is why it is only
/// read once per process for the user name, unless peak working set is enabled). Kept-open files cost three descriptors
/// per process (four with peak working set); they are capped at a quarter of the soft <c>RLIMIT_NOFILE</c> (at most
/// 32768), and processes beyond the cap are read with open-read-close, so a low limit (1024 under systemd) never
/// starves the rest of the application.
/// </para>
/// <para>
/// <b>Private bytes</b> are <c>resident - shared</c> from <c>statm</c> (RssAnon: private resident pages). This is an
/// approximation of Windows "private bytes": it leaves out swapped-out private pages and counts private file-backed
/// dirty pages as shared. Exact values (<c>smaps_rollup</c> <c>Private_*</c>) cost a page-table walk per process and
/// need ptrace access, too expensive per tick.
/// </para>
/// <para>
/// <b>I/O</b> is <c>read_bytes</c>/<c>write_bytes</c> (storage layer). A process whose <c>io</c> file is not readable
/// (denied, or a failed read this tick) has <see cref="ProcessFields.IoBytes"/> in
/// <see cref="ProcessCounters.Missing"/>, and a failed <c>statm</c> read sets <see cref="ProcessFields.PrivateBytes"/>
/// there: unknown, never 0.
/// </para>
/// <para>
/// <b>Handle counts</b> are the number of open descriptors. Listing <c>fd/</c> per process per tick would be far too
/// expensive, but since Linux 6.2 <c>statx</c> of <c>fd/</c> reports the count as its size (2.3 µs per process,
/// measured in Docker; no per-descriptor work). It is an expensive field read only while enabled, and supported only
/// when the kernel reports counts (probed on this process). Empty tables (kernel threads, zombies) report 0 like an
/// old kernel would, so they are missing rather than 0.
/// </para>
/// <para>
/// Processes that exit while being read (<c>ENOENT</c>, <c>ESRCH</c>) are skipped. A pid that is reused while its old
/// files are open fails with <c>ESRCH</c> on the old descriptor; the files are then reopened for the new process.
/// </para>
/// <para>
/// <b>Task-Manager-level fields</b> come from the same reads at no extra cost: <c>stat</c> gives page faults
/// (minflt + majflt), the nice value as <see cref="ProcessCounters.BasePriority"/>, the session id, the state
/// (<c>T</c>/<c>t</c> → suspended, <c>Z</c> → zombie) and vsize as <see cref="ProcessCounters.CommitBytes"/>;
/// <c>io</c> gives <c>syscr</c>/<c>syscw</c> as read/write operations (same permission as the bytes, marked missing
/// together). Peak working set (<c>VmHWM</c>) is only in <c>status</c> (7.6 µs per read, about 6 ms per tick at 750
/// processes), so it is an <see cref="IProcessSourceOptions.ExpensiveFields">expensive field</see>: its file is
/// opened and read only while the field is enabled, as a fourth kept-open descriptor within the same budget. Linux
/// has no "other" I/O, pool or GUI-object counters.
/// </para>
/// Sampling thread only, like every <see cref="IProcessSource"/>; <see cref="EnabledExpensiveFields"/> may be set
/// from any thread.
/// </remarks>
internal sealed class LinuxProcessSource : IProcessSource, IProcessSourceOptions, IDisposable
{
    private const ProcessFields BaseFields = ProcessFields.ParentProcessId | ProcessFields.StartTime |
        ProcessFields.CpuTime | ProcessFields.WorkingSet | ProcessFields.PrivateBytes | ProcessFields.ThreadCount |
        ProcessFields.PageFaults | ProcessFields.CommitBytes | ProcessFields.BasePriority | ProcessFields.SessionId |
        ProcessFields.Status | ProcessFields.PeakWorkingSet;

    private const int MaxHandleBudget = 32 * 1024;

    /// <summary>Linux comm names are cut at TASK_COMM_LEN - 1 = 15 bytes.</summary>
    private const int CommLength = 15;

    /// <summary>Command lines beyond this are cut (Java class paths can be hundreds of KiB).</summary>
    private const int MaxCommandLineBytes = 64 * 1024;

    private readonly ProcDirectory _proc;
    private readonly Dictionary<int, Entry> _entries = [];
    private readonly List<int> _processIds = [];
    private readonly PasswdUserNames _users;
    private readonly int _handleBudget;
    private byte[] _buffer = new byte[1024];
    private int _handlesInUse;
    private uint _generation;
    private volatile int _enabledExpensiveFields;
    private readonly bool _countsDescriptors;

    private LinuxProcessSource(ProcDirectory proc, ProcClock clock, string etcRoot, int handleBudget)
    {
        _proc = proc;
        Clock = clock;
        _handleBudget = handleBudget;
        _users = new PasswdUserNames(Path.Combine(etcRoot, "passwd"));
        _countsDescriptors = ProbeDescriptorCounts();
        SupportedFields = BaseFields | ProbeIoAccounting() |
            (_countsDescriptors ? ProcessFields.HandleCount : ProcessFields.None);
    }

    /// <summary>
    /// Stat, statm and io of every process, plus <see cref="ProcessFields.IoBytes"/> (storage bytes) and
    /// <see cref="ProcessFields.IoOperations"/> (syscr/syscw) when the kernel has them and at least one process's
    /// <c>io</c> is readable (this one's, normally). Processes whose <c>io</c> cannot be read mark both in
    /// <see cref="ProcessCounters.Missing"/>.
    /// </summary>
    public ProcessFields SupportedFields { get; }

    /// <summary>
    /// Peak working set (needs <c>status</c>, about three times the cost of <c>stat</c>) and, where the kernel reports
    /// them, handle counts (one <c>statx</c> per process).
    /// </summary>
    public ProcessFields ExpensiveFields =>
        ProcessFields.PeakWorkingSet | (_countsDescriptors ? ProcessFields.HandleCount : ProcessFields.None);

    public ProcessFields EnabledExpensiveFields
    {
        get => (ProcessFields)_enabledExpensiveFields;
        set => _enabledExpensiveFields = (int)(value & ExpensiveFields);
    }

    /// <summary>Unit conversions, shared with <see cref="LinuxProcessControl"/> so start times match exactly.</summary>
    public ProcClock Clock { get; }

    /// <summary>Descriptors currently kept open (tests).</summary>
    internal int OpenHandleCount => _handlesInUse;

    /// <summary>Processes with kept state (tests: gone processes must be released).</summary>
    internal int TrackedProcessCount => _entries.Count;

    /// <summary>True when the allocation-free libc path is used (tests).</summary>
    internal bool IsNative => _proc.IsNative;

    /// <summary>Opens the procfs root, or returns null when it cannot be listed or has no boot time.</summary>
    public static LinuxProcessSource? TryCreate(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return TryCreate(options, ProcClock.TryCreate(options), DefaultHandleBudget(), allowNative: true);
    }

    /// <summary>Test entry: explicit clock, descriptor budget and portable/native path.</summary>
    internal static LinuxProcessSource? TryCreate(LinuxPlatformOptions options, ProcClock? clock, int handleBudget,
        bool allowNative)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(handleBudget);
        if (clock is null)
        {
            return null;
        }

        var proc = ProcDirectory.TryOpen(options.ProcRoot, allowNative);
        if (proc is null)
        {
            return null;
        }

        try
        {
            return new LinuxProcessSource(proc, clock, options.EtcRoot, handleBudget);
        }
        catch
        {
            proc.Dispose();
            throw;
        }
    }

    public bool Read(List<ProcessCounters> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        processes.Clear();
        if (!_proc.TryListProcessIds(_processIds))
        {
            return false;
        }

        _generation++;
        foreach (var pid in _processIds)
        {
            if (!_entries.TryGetValue(pid, out var entry))
            {
                entry = new Entry(pid);
                _entries.Add(pid, entry);
            }

            if (TryReadCounters(entry, out var counters))
            {
                entry.Generation = _generation;
                processes.Add(counters);
            }
        }

        // Dictionary entries may be removed while enumerating (.NET Core 3.0+), so this needs no extra list.
        foreach (var (pid, entry) in _entries)
        {
            if (entry.Generation != _generation)
            {
                Release(entry);
                _entries.Remove(pid);
            }
        }

        return processes.Count > 0;
    }

    public bool TryGetDetails(int processId, long startTimeTicks, [MaybeNullWhen(false)] out ProcessDetails details)
    {
        details = null;
        if (processId <= 0 || !TryReadStartTime(processId, out var start, out var comm) || start != startTimeTicks)
        {
            return false;
        }

        var directory = Path.Combine(_proc.Root, processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var executable = ReadLinkOrNull(Path.Combine(directory, "exe"));
        var commandLine = ReadFileOrNull(Path.Combine(directory, "cmdline"), MaxCommandLineBytes);
        var status = ReadFileOrNull(Path.Combine(directory, "status"), 16 * 1024);
        string? user = null;
        if (status is not null && ProcPidParser.TryParseEffectiveUid(status, out var uid))
        {
            user = _users.GetName(uid);
        }

        // Who logged in (survives su/sudo) and the systemd unit; both world-readable, so no root needed.
        string? sessionUser = null;
        if (ReadFileOrNull(Path.Combine(directory, "loginuid"), 32) is { } loginUid &&
            ProcPidParser.TryParseLoginUid(loginUid, out var loginId))
        {
            sessionUser = _users.GetName(loginId);
        }

        var cgroup = ReadFileOrNull(Path.Combine(directory, "cgroup"), 8 * 1024);
        var unit = cgroup is null ? null : ProcPidParser.SystemdUnit(cgroup);

        var argument0 = commandLine is null ? null : Encoding.UTF8.GetString(ProcPidParser.FirstArgument(commandLine));
        var name = ChooseName(comm, executable, argument0);
        var joined = commandLine is null ? null : ProcPidParser.JoinCommandLine(commandLine);

        // The process may have exited and its pid been reused while the other files were read.
        if (!TryReadStartTime(processId, out var after, out _) || after != startTimeTicks)
        {
            return false;
        }

        details = new ProcessDetails(name, executable, joined, user, SessionUserName: sessionUser, Services: unit);
        return true;
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
        {
            Release(entry);
        }

        _entries.Clear();
        _proc.Dispose();
    }

    /// <summary>
    /// The comm name is cut at 15 bytes ("gnome-shell-cal"). When it is, the executable's or argv[0]'s file name is
    /// used if it starts with the comm name: the same process, named in full. Otherwise the kernel's name stands.
    /// </summary>
    internal static string ChooseName(string comm, string? executablePath, string? argument0)
    {
        if (Encoding.UTF8.GetByteCount(comm) < CommLength)
        {
            return comm;
        }

        foreach (var candidate in (ReadOnlySpan<string?>)[executablePath, argument0])
        {
            if (candidate is null)
            {
                continue;
            }

            var fileName = Path.GetFileName(StripDeleted(candidate));
            if (fileName.Length > comm.Length && fileName.StartsWith(comm, StringComparison.Ordinal))
            {
                return fileName;
            }
        }

        return comm;
    }

    private static string StripDeleted(string path) =>
        path.EndsWith(" (deleted)", StringComparison.Ordinal) ? path[..^" (deleted)".Length] : path;

    private bool TryReadCounters(Entry entry, out ProcessCounters counters)
    {
        counters = default;
        var status = ReadFile(entry, PidFile.Stat, out var length);
        if (status == ProcFileStatus.Gone && entry.HasHandles)
        {
            // The kept descriptor belongs to a process that exited; the pid is listed again, so it was reused.
            Release(entry);
            status = ReadFile(entry, PidFile.Stat, out length);
        }

        if (status != ProcFileStatus.Ok || !ProcPidParser.TryParseStat(_buffer.AsSpan(0, length), out var stat))
        {
            return false;
        }

        var start = Clock.ToStartTimeTicks(stat.StartTicks);
        if (entry.StartTimeTicks != start)
        {
            // New process (or a reused pid read with open-read-close): forget what was learned about the old one.
            entry.StartTimeTicks = start;
            entry.IoUnavailable = false;
        }

        counters.ProcessId = entry.ProcessId;
        counters.ParentProcessId = stat.ParentProcessId;
        counters.StartTimeTicks = start;
        counters.CpuTimeTicks = Clock.ToTimeSpanTicks(stat.UserTicks + stat.SystemTicks);
        counters.ThreadCount = stat.ThreadCount;
        counters.WorkingSetBytes = stat.ResidentPages * Clock.PageSize;
        counters.PageFaults = stat.MinorFaults + stat.MajorFaults;
        counters.CommitBytes = stat.VirtualBytes;
        counters.BasePriority = stat.Nice;
        counters.SessionId = stat.SessionId;
        counters.Status = stat.IsZombie ? ProcessStatus.Zombie
            : stat.IsStopped ? ProcessStatus.Suspended
            : ProcessStatus.Running;

        if (ReadFile(entry, PidFile.Statm, out length) == ProcFileStatus.Ok &&
            ProcPidParser.TryParseStatm(_buffer.AsSpan(0, length), out var resident, out var shared))
        {
            // statm is read after stat: take both memory numbers from it so they are consistent with each other.
            counters.WorkingSetBytes = resident * Clock.PageSize;
            counters.PrivateBytes = resident > shared ? (resident - shared) * Clock.PageSize : 0;
        }
        else
        {
            // Not read this tick (descriptor limit, a racing exit, …): unknown, not zero. The working set from stat
            // stands.
            counters.Missing |= ProcessFields.PrivateBytes;
        }

        const ProcessFields ioFields = ProcessFields.IoBytes | ProcessFields.IoOperations;
        if ((SupportedFields & ioFields) != 0 && !entry.IoUnavailable)
        {
            var io = ReadFile(entry, PidFile.Io, out length);
            PidIo values = default;
            var hasBytes = io == ProcFileStatus.Ok && ProcPidParser.TryParseIo(_buffer.AsSpan(0, length), out values);
            if (hasBytes)
            {
                counters.IoReadBytes = values.ReadBytes;
                counters.IoWriteBytes = values.WriteBytes;
            }
            else
            {
                // Any failed read is "unknown" for this tick, never 0: a 0 would become the tracker's previous value
                // and the next good read would show the process's lifetime I/O as one interval's rate.
                counters.Missing |= ProcessFields.IoBytes;
            }

            if (values.HasCalls)
            {
                counters.IoReadOperations = values.ReadCalls;
                counters.IoWriteOperations = values.WriteCalls;
            }
            else
            {
                counters.Missing |= ProcessFields.IoOperations;
            }

            if (!hasBytes && !values.HasCalls && io is ProcFileStatus.Denied or ProcFileStatus.Ok)
            {
                // Permission is checked on open and again on every read (ptrace access); it does not come back for
                // this process, so stop trying and give the descriptor back. Other failures (EMFILE, a racing exit)
                // are retried next tick.
                entry.IoUnavailable = true;
                Close(ref entry.Io);
            }
        }

        if (entry.IoUnavailable)
        {
            counters.Missing |= ioFields;
        }

        ReadPeakWorkingSet(entry, ref counters);
        if (_countsDescriptors)
        {
            var count = (EnabledExpensiveFields & ProcessFields.HandleCount) != 0
                ? _proc.CountDescriptors(entry.ProcessId)
                : -1;
            if (count is >= 0 and <= int.MaxValue)
            {
                counters.HandleCount = (int)count;
            }
            else
            {
                counters.Missing |= ProcessFields.HandleCount;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether descriptor counts can be read: this process (or, in a fixture tree, any listed one) has one.
    /// </summary>
    private bool ProbeDescriptorCounts()
    {
        if (_proc.IsNative)
        {
            return _proc.CountDescriptors(Environment.ProcessId) > 0;
        }

        if (!_proc.TryListProcessIds(_processIds))
        {
            return false;
        }

        foreach (var pid in _processIds)
        {
            if (_proc.CountDescriptors(pid) > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>VmHWM from <c>status</c>, only while enabled; otherwise the field is missing, never 0.</summary>
    private void ReadPeakWorkingSet(Entry entry, ref ProcessCounters counters)
    {
        if ((EnabledExpensiveFields & ProcessFields.PeakWorkingSet) == 0)
        {
            // Switched off (or never on): give its descriptor back.
            Close(ref entry.Status);
            counters.Missing |= ProcessFields.PeakWorkingSet;
            return;
        }

        if (ReadFile(entry, PidFile.Status, out var length) == ProcFileStatus.Ok &&
            ProcPidParser.TryParsePeakResident(_buffer.AsSpan(0, length), out var peak))
        {
            counters.PeakWorkingSetBytes = peak;
        }
        else
        {
            // Kernel threads and zombies have no VmHWM.
            counters.Missing |= ProcessFields.PeakWorkingSet;
        }
    }

    /// <summary>Reads one file of a process: from its kept descriptor, opening it if the budget allows.</summary>
    private ProcFileStatus ReadFile(Entry entry, PidFile file, out int length)
    {
        ref var handle = ref entry.HandleOf(file);
        if (handle is null)
        {
            if (_handlesInUse >= _handleBudget)
            {
                return _proc.ReadOnce(entry.ProcessId, file, ref _buffer, out length);
            }

            var opened = _proc.TryOpen(entry.ProcessId, file, out handle);
            if (opened != ProcFileStatus.Ok)
            {
                length = 0;
                return opened;
            }

            _handlesInUse++;
        }

        return ProcDirectory.Read(handle!, ref _buffer, out length);
    }

    private bool TryReadStartTime(int processId, out long startTimeTicks, out string comm)
    {
        startTimeTicks = 0;
        comm = "";
        if (_proc.ReadOnce(processId, PidFile.Stat, ref _buffer, out var length) != ProcFileStatus.Ok)
        {
            return false;
        }

        var content = _buffer.AsSpan(0, length);
        if (!ProcPidParser.TryParseStat(content, out var stat))
        {
            return false;
        }

        startTimeTicks = Clock.ToStartTimeTicks(stat.StartTicks);
        comm = Encoding.UTF8.GetString(ProcPidParser.CommandName(content));
        return true;
    }

    /// <summary>
    /// Which of <see cref="ProcessFields.IoBytes"/> and <see cref="ProcessFields.IoOperations"/> the kernel has.
    /// </summary>
    private ProcessFields ProbeIoAccounting()
    {
        // This process's own io is normally readable; fixture trees have no "self", so try the listed processes.
        var self = Path.Combine(_proc.Root, "self", "io");
        if (ReadFileOrNull(self, 4096) is { } own)
        {
            return IoFields(own);
        }

        if (!_proc.TryListProcessIds(_processIds))
        {
            return ProcessFields.None;
        }

        foreach (var pid in _processIds)
        {
            if (_proc.ReadOnce(pid, PidFile.Io, ref _buffer, out var length) == ProcFileStatus.Ok &&
                IoFields(_buffer.AsSpan(0, length)) is var fields and not ProcessFields.None)
            {
                return fields;
            }
        }

        return ProcessFields.None;
    }

    private static ProcessFields IoFields(ReadOnlySpan<byte> io)
    {
        var hasBytes = ProcPidParser.TryParseIo(io, out PidIo values);
        return (hasBytes ? ProcessFields.IoBytes : ProcessFields.None) |
            (values.HasCalls ? ProcessFields.IoOperations : ProcessFields.None);
    }

    private void Release(Entry entry)
    {
        Close(ref entry.Stat);
        Close(ref entry.Statm);
        Close(ref entry.Io);
        Close(ref entry.Status);
    }

    private void Close(ref SafeFileHandle? handle)
    {
        if (handle is not null)
        {
            handle.Dispose();
            handle = null;
            _handlesInUse--;
        }
    }

    private static int DefaultHandleBudget()
    {
        if (!ProcessNative.IsSupported)
        {
            return MaxHandleBudget;
        }

        unsafe
        {
            var limits = stackalloc ulong[2];
            if (ProcessNative.GetRLimit(ProcessNative.RLimitNoFile, limits) != 0)
            {
                // Unknown limit: assume the common default soft limit of 1024.
                return 1024 / 4;
            }

            return (int)Math.Min(limits[0] / 4, MaxHandleBudget);
        }
    }

    private static string? ReadLinkOrNull(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kernel threads have no executable; other users' processes deny it (EACCES).
            return null;
        }
    }

    /// <summary>Reads a procfs file of unknown size (stat size is 0), up to <paramref name="maxBytes"/>.</summary>
    private static byte[]? ReadFileOrNull(string path, int maxBytes)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[Math.Min(4096, maxBytes)];
            var total = 0;
            while (true)
            {
                var read = RandomAccess.Read(handle, buffer.AsSpan(total), total);
                if (read <= 0)
                {
                    break;
                }

                total += read;
                if (total == buffer.Length)
                {
                    if (buffer.Length >= maxBytes)
                    {
                        break;
                    }

                    Array.Resize(ref buffer, Math.Min(buffer.Length * 2, maxBytes));
                }
            }

            return buffer.AsSpan(0, total).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What is kept per process between reads.</summary>
    private sealed class Entry(int processId)
    {
        public readonly int ProcessId = processId;
        public uint Generation;
        public long StartTimeTicks;
        public bool IoUnavailable;
        public SafeFileHandle? Stat;
        public SafeFileHandle? Statm;
        public SafeFileHandle? Io;
        public SafeFileHandle? Status;

        public bool HasHandles => Stat is not null || Statm is not null || Io is not null || Status is not null;

        public ref SafeFileHandle? HandleOf(PidFile file)
        {
            switch (file)
            {
                case PidFile.Stat:
                    return ref Stat;
                case PidFile.Statm:
                    return ref Statm;
                case PidFile.Status:
                    return ref Status;
                default:
                    return ref Io;
            }
        }
    }
}
