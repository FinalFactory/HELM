using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Helm.Collector;

/// <summary>How this collector restarts when a client asks (<c>RestartCollector</c>).</summary>
internal enum RestartMode
{
    /// <summary>Not offered: a collector started by hand, or the Windows service (its recovery actions only follow failures).</summary>
    None,

    /// <summary>Exit with <see cref="Ipc.CollectorExitCodes.Restart"/>; systemd or launchd starts it again.</summary>
    Supervisor,

    /// <summary>No supervisor: start a new collector with the same arguments, then exit.</summary>
    Relaunch,
}

/// <summary>Decides how the collector restarts, and finds out whether systemd or launchd supervises it.</summary>
internal static partial class CollectorRestart
{
    /// <summary>
    /// The restart path for this collector. A child ("with UI") or session collector without a supervisor relaunches
    /// itself; under systemd or launchd it exits with the restart code. A collector started by hand and the Windows
    /// service do not offer restarts.
    /// </summary>
    public static RestartMode ModeFor(CollectorOptions options, string? supervisor)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Service)
        {
            return RestartMode.None;
        }

        if (supervisor is not null)
        {
            return RestartMode.Supervisor;
        }

        return options.Role is "child" or "session" ? RestartMode.Relaunch : RestartMode.None;
    }

    /// <summary>
    /// "systemd" when systemd started this process as a unit (it sets <c>INVOCATION_ID</c> and is the parent),
    /// "launchd" when launchd runs it as a job (<c>XPC_SERVICE_NAME</c> set, parent pid 1), else null. Checking the
    /// parent as well keeps a collector started from a terminal that inherited the variable from being mistaken
    /// for a supervised one.
    /// </summary>
    public static string? DetectSupervisor()
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("INVOCATION_ID") is { Length: > 0 })
        {
            return IsSystemd(GetParentProcessId()) ? "systemd" : null;
        }

        if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("XPC_SERVICE_NAME") is { Length: > 0 } job &&
            job != "0" && GetParentProcessId() == 1)
        {
            return "launchd";
        }

        return null;
    }

    [SupportedOSPlatform("linux")]
    private static bool IsSystemd(int parent)
    {
        try
        {
            return File.ReadAllText($"/proc/{parent.ToString(CultureInfo.InvariantCulture)}/comm").Trim() == "systemd";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    [LibraryImport("libc", EntryPoint = "getppid")]
    private static partial int GetParentProcessId();
}
