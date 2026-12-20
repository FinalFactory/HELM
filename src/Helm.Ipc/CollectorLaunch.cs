using System.Diagnostics;
using Helm.Runtime.Settings;

namespace Helm.Ipc;

/// <summary>
/// Starting a collector process: where its executable is and how its command line is spelled. The one place both
/// the app and the collector use for that.
/// </summary>
public static class CollectorLaunch
{
    /// <summary>Overrides the executable location (development, unusual installs).</summary>
    public const string ExecutableVariable = "HELM_COLLECTOR";

    public static string ExecutableName => OperatingSystem.IsWindows() ? "helm-collector.exe" : "helm-collector";

    /// <summary>
    /// Variables by which systemd (<c>INVOCATION_ID</c>) and launchd (<c>XPC_SERVICE_NAME</c>) mark the processes they
    /// supervise. A collector the app or another collector starts must not inherit them, or it would take itself for
    /// a supervised one and leave its restart to a supervisor that does not exist.
    /// </summary>
    public static IReadOnlyList<string> SupervisorVariables { get; } = ["INVOCATION_ID", "XPC_SERVICE_NAME"];

    /// <summary>Command-line spelling of a run mode: <c>with-ui</c>, <c>with-session</c>, <c>always-on</c>.</summary>
    public static string ToArgument(RunMode mode) => mode switch
    {
        RunMode.WithUi => "with-ui",
        RunMode.WithSession => "with-session",
        RunMode.AlwaysOn => "always-on",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static bool TryParseRunMode(string? text, out RunMode mode)
    {
        foreach (var candidate in (ReadOnlySpan<RunMode>)[RunMode.WithUi, RunMode.WithSession, RunMode.AlwaysOn])
        {
            if (string.Equals(text?.Replace('_', '-'), ToArgument(candidate), StringComparison.OrdinalIgnoreCase))
            {
                mode = candidate;
                return true;
            }
        }

        mode = default;
        return false;
    }

    /// <summary>
    /// The collector executable: <see cref="ExecutableVariable"/> when set, else next to the running program (the
    /// publish scripts put both binaries in one folder). Null when there is none.
    /// </summary>
    public static string? FindExecutable()
    {
        if (Environment.GetEnvironmentVariable(ExecutableVariable) is { Length: > 0 } configured)
        {
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;
        }

        var nextToApp = Path.Combine(AppContext.BaseDirectory, ExecutableName);
        return File.Exists(nextToApp) ? nextToApp : null;
    }

    /// <summary>
    /// Starts a collector in the background (no window). With <paramref name="parentProcessId"/> it exits when that
    /// process exits ("with UI"); without, it outlives the caller ("with session").
    /// </summary>
    /// <returns>The started process, or null with the reason when there is no executable or it could not start.</returns>
    public static Process? Start(string executable, RunMode mode, string socketPath, int? parentProcessId,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(socketPath);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        start.ArgumentList.Add("--run-mode");
        start.ArgumentList.Add(ToArgument(mode));
        start.ArgumentList.Add("--socket");
        start.ArgumentList.Add(socketPath);
        if (parentProcessId is { } parent)
        {
            start.ArgumentList.Add("--parent-pid");
            start.ArgumentList.Add(parent.ToString(CultureInfo.InvariantCulture));
        }

        return StartDetached(start, out error);
    }

    /// <summary>
    /// Starts <paramref name="executable"/> again with the same <paramref name="arguments"/>, in the background: a
    /// collector without a supervisor uses it to restart itself (<see cref="CollectorExitCodes.Restart"/>). The caller
    /// must have released its socket and instance lock first, or the new process exits at once.
    /// </summary>
    public static Process? Relaunch(string executable, IReadOnlyList<string> arguments, out string? error)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return StartDetached(start, out error);
    }

    private static Process? StartDetached(ProcessStartInfo start, out string? error)
    {
        foreach (var variable in SupervisorVariables)
        {
            start.Environment.Remove(variable);
        }

        try
        {
            error = null;
            return Process.Start(start) ?? throw new InvalidOperationException("The process did not start.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            error = $"{start.FileName} could not be started: {ex.Message}";
            return null;
        }
    }
}
