using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Processes;

/// <summary>
/// Opens a process by (pid, start time), so an action never hits a different process that got the same id after the
/// original one exited. Shared by the process source (details) and process control.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ProcessHandles
{
    /// <summary>Why <see cref="Open"/> returned no handle.</summary>
    public enum OpenFailure
    {
        None,
        AccessDenied,

        /// <summary>No process with this id, or it has exited, or the id now belongs to a newer process.</summary>
        Gone,
        Other,
    }

    private static readonly long FileTimeEpochTicks = DateTime.FromFileTimeUtc(0).Ticks;

    /// <summary>
    /// FILETIME (UTC) to <see cref="DateTime"/> ticks (UTC). A missing create time (0, as for the Idle process) stays
    /// 0 = unknown: 1601-01-01 would be an invented value.
    /// </summary>
    public static long ToStartTicks(long fileTime) => fileTime <= 0 ? 0 : fileTime + FileTimeEpochTicks;

    /// <summary>
    /// Opens <paramref name="processId"/> with <paramref name="access"/> (plus the limited query right needed for the
    /// check) and verifies that it is still running and started at <paramref name="startTimeTicks"/>.
    /// </summary>
    /// <returns>The handle (close with <see cref="CloseProcessHandle"/>), or 0.</returns>
    public static nint Open(int processId, long startTimeTicks, uint access, out OpenFailure failure,
        out int error)
    {
        error = 0;
        if (processId <= 0)
        {
            // Pid 0 is the Idle "process"; OpenProcess(0) fails with invalid parameter anyway.
            failure = OpenFailure.Gone;
            return 0;
        }

        var handle = OpenProcess(access | ProcessQueryLimitedInformation, 0, (uint)processId);
        if (handle == 0)
        {
            error = Marshal.GetLastPInvokeError();
            failure = error switch
            {
                ErrorAccessDenied => OpenFailure.AccessDenied,
                ErrorInvalidParameter => OpenFailure.Gone,
                _ => OpenFailure.Other,
            };
            return 0;
        }

        if (!GetProcessTimes(handle, out var creation, out var exit, out _, out _))
        {
            error = Marshal.GetLastPInvokeError();
            CloseProcessHandle(handle);
            failure = OpenFailure.Other;
            return 0;
        }

        // An exited process stays openable while anyone holds a handle to it; its exit time is then set.
        if (exit != 0 || ToStartTicks(creation) != startTimeTicks)
        {
            CloseProcessHandle(handle);
            failure = OpenFailure.Gone;
            return 0;
        }

        failure = OpenFailure.None;
        return handle;
    }

    /// <summary>A message for the user, saying what failed and why.</summary>
    public static string Describe(string action, int processId, OpenFailure failure, int error) => failure switch
    {
        OpenFailure.AccessDenied => string.Create(CultureInfo.InvariantCulture,
            $"Cannot {action} process {processId}: access denied. It runs elevated, belongs to another user or is protected."),
        OpenFailure.Gone => string.Create(CultureInfo.InvariantCulture,
            $"Cannot {action} process {processId}: it is no longer running."),
        _ => DescribeError(action, processId, error),
    };

    public static string DescribeError(string action, int processId, int error) => error == ErrorAccessDenied
        ? Describe(action, processId, OpenFailure.AccessDenied, error)
        : string.Create(CultureInfo.InvariantCulture,
            $"Cannot {action} process {processId}: Windows error {error} ({Marshal.GetPInvokeErrorMessage(error)}).");
}
