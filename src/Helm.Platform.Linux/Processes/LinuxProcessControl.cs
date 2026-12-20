using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;

namespace Helm.Platform.Linux.Processes;

/// <summary>
/// Ends processes with <c>SIGTERM</c> and sets their nice value. Every call first checks that the pid still belongs
/// to the process with the given start time, so a reused pid is never signalled. Thread-safe (no mutable state);
/// called from the UI thread.
/// </summary>
/// <remarks>
/// <para>
/// <b>Terminate</b> opens a pidfd (<c>pidfd_open</c>, Linux 5.3 and glibc 2.36) before checking the start time and
/// signals through it, so the check and the signal refer to the same process with no race. Without pidfd support it
/// falls back to <c>kill</c> right after the check (a pid reused within those microseconds would be hit; the
/// kernel hands out pids cyclically, so that needs a full wrap of the pid space in between). <c>SIGTERM</c> lets the
/// process clean up; a process can catch or ignore it.
/// </para>
/// <para>
/// <b>Priority</b> is the nice value of every thread: on Linux nice is per thread and <c>setpriority(PRIO_PROCESS,
/// pid)</c> changes only the main thread, so all of <c>/proc/&lt;pid&gt;/task</c> is set (threads created later
/// inherit from their creator). Raising the priority above the current value needs <c>CAP_SYS_NICE</c> (or a
/// matching <c>RLIMIT_NICE</c>); that includes going back to Normal after lowering it.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class LinuxProcessControl : IProcessControl
{
    private static bool _pidFdUnavailable;

    private readonly string _procRoot;
    private readonly ProcClock _clock;

    public LinuxProcessControl(LinuxPlatformOptions options, ProcClock clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        _procRoot = options.ProcRoot;
        _clock = clock;
    }

    /// <summary>Nice value for each priority: Idle 19, BelowNormal 10, Normal 0, AboveNormal -5, High -10.</summary>
    internal static int NiceValue(ProcessPriority priority) => priority switch
    {
        ProcessPriority.Idle => 19,
        ProcessPriority.BelowNormal => 10,
        ProcessPriority.Normal => 0,
        ProcessPriority.AboveNormal => -5,
        ProcessPriority.High => -10,
        _ => throw new ArgumentOutOfRangeException(nameof(priority), priority, null),
    };

    public bool TryTerminate(int processId, long startTimeTicks, out string? failure)
    {
        if (processId <= 0)
        {
            // kill(0) and kill(-1) signal process groups or every process: never pass them through.
            failure = "Invalid process id.";
            return false;
        }

        var pidFd = OpenPidFd(processId, out var openErrno);
        if (pidFd < 0 && openErrno == ProcessNative.ESrch)
        {
            failure = ExitedMessage;
            return false;
        }

        try
        {
            if (!IsSameProcess(processId, startTimeTicks))
            {
                failure = ExitedMessage;
                return false;
            }

            int result;
            unsafe
            {
                result = pidFd >= 0
                    ? ProcessNative.PidFdSendSignal(pidFd, ProcessNative.SigTerm, null, 0)
                    : ProcessNative.Kill(processId, ProcessNative.SigTerm);
            }

            if (result == 0)
            {
                failure = null;
                return true;
            }

            failure = DescribeSignalError(Marshal.GetLastPInvokeError());
            return false;
        }
        finally
        {
            if (pidFd >= 0)
            {
                _ = ProcessNative.Close(pidFd);
            }
        }
    }

    public bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure)
    {
        if (processId <= 0)
        {
            // setpriority(PRIO_PROCESS, 0) would change the calling thread.
            failure = "Invalid process id.";
            return false;
        }

        if (!Enum.IsDefined(priority))
        {
            failure = "Unknown priority.";
            return false;
        }

        if (!IsSameProcess(processId, startTimeTicks))
        {
            failure = ExitedMessage;
            return false;
        }

        var nice = NiceValue(priority);
        // The main thread first: its result decides, and a process without a readable task list still gets it.
        if (ProcessNative.SetPriority(ProcessNative.PrioProcess, (uint)processId, nice) != 0)
        {
            failure = DescribePriorityError(Marshal.GetLastPInvokeError(), nice);
            return false;
        }

        foreach (var threadId in ThreadIds(processId))
        {
            if (threadId != processId &&
                ProcessNative.SetPriority(ProcessNative.PrioProcess, (uint)threadId, nice) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno != ProcessNative.ESrch)
                {
                    // The thread exited in between, which is fine; anything else leaves the process half changed.
                    failure = DescribePriorityError(errno, nice);
                    return false;
                }
            }
        }

        failure = null;
        return true;
    }

    internal const string ExitedMessage = "The process has already exited.";

    internal static string DescribeSignalError(int errno) => errno switch
    {
        ProcessNative.EPerm => "Permission denied: the process belongs to another user. Ending it needs root.",
        ProcessNative.ESrch => ExitedMessage,
        _ => string.Create(CultureInfo.InvariantCulture, $"The process could not be ended (errno {errno})."),
    };

    internal static string DescribePriorityError(int errno, int nice) => errno switch
    {
        ProcessNative.EAcces => string.Create(CultureInfo.InvariantCulture,
            $"Raising the priority (nice {nice}) needs the CAP_SYS_NICE capability (root outside containers).") +
            " Without it a priority can only be lowered.",
        ProcessNative.EPerm => "Permission denied: the process belongs to another user. Changing it needs root.",
        ProcessNative.ESrch => ExitedMessage,
        _ => string.Create(CultureInfo.InvariantCulture, $"The priority could not be changed (errno {errno})."),
    };

    /// <summary>True when <c>{proc}/&lt;pid&gt;/stat</c> still shows the start time the caller knows.</summary>
    private bool IsSameProcess(int processId, long startTimeTicks)
    {
        try
        {
            var content = File.ReadAllBytes(Path.Combine(_procRoot,
                processId.ToString(CultureInfo.InvariantCulture), "stat"));
            return ProcPidParser.TryParseStat(content, out var stat) &&
                _clock.ToStartTimeTicks(stat.StartTicks) == startTimeTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private List<int> ThreadIds(int processId)
    {
        var threads = new List<int>();
        try
        {
            var task = Path.Combine(_procRoot, processId.ToString(CultureInfo.InvariantCulture), "task");
            foreach (var directory in Directory.EnumerateDirectories(task))
            {
                if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var threadId) && threadId > 0)
                {
                    threads.Add(threadId);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The process exited after the main thread was set: nothing left to change.
        }

        return threads;
    }

    /// <summary>Opens a pidfd, or returns -1 (with errno, or 0 when pidfds are not available at all).</summary>
    private static int OpenPidFd(int processId, out int errno)
    {
        errno = 0;
        if (_pidFdUnavailable)
        {
            return -1;
        }

        try
        {
            var fd = ProcessNative.PidFdOpen(processId, 0);
            if (fd >= 0)
            {
                return fd;
            }

            errno = Marshal.GetLastPInvokeError();
            if (errno == ProcessNative.ENoSys)
            {
                _pidFdUnavailable = true;
                errno = 0;
            }

            return -1;
        }
        catch (EntryPointNotFoundException)
        {
            // glibc before 2.36 or a C library without the wrapper: use kill.
            _pidFdUnavailable = true;
            return -1;
        }
    }
}
