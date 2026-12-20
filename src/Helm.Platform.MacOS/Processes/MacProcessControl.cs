using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;

namespace Helm.Platform.MacOS.Processes;

/// <summary>
/// Ends processes with <c>SIGTERM</c> and sets their nice value with <c>setpriority(PRIO_PROCESS)</c> (process-wide
/// on macOS). Each call first checks that the pid still has the given start time. Stateless, so thread-safe.
/// </summary>
/// <remarks>
/// macOS has no pidfd: a pid reused between the check and the signal (microseconds) would be hit, which needs the
/// whole pid space (99998) to wrap in between. Raising the priority above the current one needs root (<c>EACCES</c>).
/// Compiles; untested on macOS (no Mac available).
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed class MacProcessControl : IProcessControl
{
    internal const string ExitedMessage = "The process has already exited.";

    /// <summary>Nice value per priority, the same scale as on Linux: 19, 10, 0, -5, -10.</summary>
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

        if (!IsSameProcess(processId, startTimeTicks))
        {
            failure = ExitedMessage;
            return false;
        }

        if (LibProc.Kill(processId, LibProc.SigTerm) == 0)
        {
            failure = null;
            return true;
        }

        failure = Describe(Marshal.GetLastPInvokeError(), "ended");
        return false;
    }

    public bool TrySetPriority(int processId, long startTimeTicks, ProcessPriority priority, out string? failure)
    {
        if (processId <= 0)
        {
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
        if (LibProc.SetPriority(LibProc.PrioProcess, (uint)processId, nice) == 0)
        {
            failure = null;
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        failure = errno == LibProc.EAcces
            ? string.Create(CultureInfo.InvariantCulture,
                $"Raising the priority (nice {nice}) needs administrator rights.") +
                " Without them a priority can only be lowered."
            : Describe(errno, "changed");
        return false;
    }

    internal static string Describe(int errno, string action) => errno switch
    {
        LibProc.EPerm => string.Create(CultureInfo.InvariantCulture,
            $"Permission denied: the process belongs to another user and can only be {action}") +
            " with administrator rights.",
        LibProc.ESrch => ExitedMessage,
        _ => string.Create(CultureInfo.InvariantCulture, $"The process could not be {action} (errno {errno})."),
    };

    private static bool IsSameProcess(int processId, long startTimeTicks) =>
        MacProcessInfo.TryGetStartTime(processId, out var start) && start == startTimeTicks;
}
