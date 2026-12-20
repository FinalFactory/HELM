using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Ipc;
using Helm.Ipc.CollectorService;
using Helm.Ipc.Security;

namespace Helm.Collector;

/// <summary>
/// Elevated one-shot system service installer/updater/uninstaller invoked by <c>helm</c> (via UAC or <c>pkexec</c>)
/// or directly from an elevated shell. Keeps standalone releases self-contained without requiring external scripts.
/// </summary>
internal static class ServiceInstaller
{
    private static readonly TimeSpan StateWaitTimeout = TimeSpan.FromSeconds(15);

    public static int Execute(CollectorOptions options)
    {
        var action = options.ServiceAction!.Value;
        CollectorActionResult result;
        if (OperatingSystem.IsWindows())
        {
            result = RunWindows(action, options);
        }
        else if (OperatingSystem.IsLinux())
        {
            result = RunLinux(action, options);
        }
        else
        {
            result = new CollectorActionResult(false, "System service management via CLI is not implemented on this OS.");
        }

        WriteResult(options.ResultFile, result);
        if (result.Succeeded)
        {
            Console.WriteLine(result.Message);
            return CollectorExitCodes.Stopped;
        }

        Console.Error.WriteLine(result.Message);
        return CollectorExitCodes.Failed;
    }

    [SupportedOSPlatform("windows")]
    private static CollectorActionResult RunWindows(CollectorServiceAction action, CollectorOptions options)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            return new CollectorActionResult(false, "Administrator permission is required to manage the Windows service.");
        }

        const string name = CollectorInstallPaths.WindowsServiceName;
        var source = options.SourcePath ?? Environment.ProcessPath;

        try
        {
            switch (action)
            {
                case CollectorServiceAction.Install:
                {
                    if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                    {
                        return new CollectorActionResult(false, "The source helm-collector executable was not found.");
                    }

                    if (!SystemDirectorySecurity.TrySecure(CollectorPaths.SystemStateDirectory, out var aclError))
                    {
                        return new CollectorActionResult(false, aclError ?? "Could not secure the system state folder.");
                    }

                    var existing = WindowsServiceQuery.Query(name);
                    if (existing.Exists)
                    {
                        if (existing.IsRunning)
                        {
                            RunProcess("sc.exe", ["stop", name], out _);
                            WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceStopped, StateWaitTimeout);
                        }

                        var del = RunProcess("sc.exe", ["delete", name], out var delOut);
                        if (del != 0)
                        {
                            return new CollectorActionResult(false, $"Could not replace existing service: {delOut}");
                        }

                        Thread.Sleep(500);
                    }

                    var target = CollectorInstallPaths.WindowsSystemExecutable;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    CopyWithRetry(source, target);

                    var binArgs = "--run-mode always-on --service" + (options.AcceptChanges ? " --accept-changes" : "");
                    var binPath = $"\"{target}\" {binArgs}";
                    var create = RunProcess("sc.exe",
                        ["create", name, "binPath=", binPath, "start=", "auto", "obj=", "LocalSystem", "DisplayName=", "HELM collector"],
                        out var createOut);
                    if (create != 0)
                    {
                        return new CollectorActionResult(false, $"Could not create Windows service: {createOut}");
                    }

                    RunProcess("sc.exe",
                        ["description", name, "Samples sensors and keeps the HELM history while no HELM window is open."],
                        out _);
                    RunProcess("sc.exe",
                        ["failure", name, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000"],
                        out _);

                    var start = RunProcess("sc.exe", ["start", name], out var startOut);
                    if (start != 0)
                    {
                        return new CollectorActionResult(false, $"Service created, but starting failed: {startOut}");
                    }

                    WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceRunning, TimeSpan.FromSeconds(10));
                    return new CollectorActionResult(true, "System service installed and started.");
                }

                case CollectorServiceAction.Update:
                {
                    if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                    {
                        return new CollectorActionResult(false, "The source helm-collector executable was not found.");
                    }

                    var state = WindowsServiceQuery.Query(name);
                    if (!state.Exists)
                    {
                        return new CollectorActionResult(false, "The helm-collector Windows service is not installed.");
                    }

                    var (imagePath, _) = WindowsServiceQuery.ReadRegistryConfig(name);
                    var target = CollectorBinaryCheck.TryExtractExecutablePath(imagePath) ?? CollectorInstallPaths.WindowsSystemExecutable;
                    if (state.IsRunning)
                    {
                        RunProcess("sc.exe", ["stop", name], out _);
                        if (!WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceStopped, StateWaitTimeout))
                        {
                            return new CollectorActionResult(false, "Timed out waiting for the helm-collector service to stop.");
                        }
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    CopyWithRetry(source, target);

                    var start = RunProcess("sc.exe", ["start", name], out var startOut);
                    if (start != 0)
                    {
                        return new CollectorActionResult(false, $"Service binary updated, but restarting failed: {startOut}");
                    }

                    WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceRunning, TimeSpan.FromSeconds(10));
                    return new CollectorActionResult(true, "System service updated and restarted.");
                }

                case CollectorServiceAction.Start:
                {
                    var state = WindowsServiceQuery.Query(name);
                    if (!state.Exists)
                    {
                        return new CollectorActionResult(false, "The helm-collector Windows service is not installed.");
                    }

                    if (state.IsRunning)
                    {
                        return new CollectorActionResult(true, "System service is already running.");
                    }

                    var start = RunProcess("sc.exe", ["start", name], out var startOut);
                    if (start != 0)
                    {
                        return new CollectorActionResult(false, $"Could not start service: {startOut}");
                    }

                    WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceRunning, TimeSpan.FromSeconds(10));
                    return new CollectorActionResult(true, "System service started.");
                }

                case CollectorServiceAction.Stop:
                {
                    var state = WindowsServiceQuery.Query(name);
                    if (!state.Exists)
                    {
                        return new CollectorActionResult(false, "The helm-collector Windows service is not installed.");
                    }

                    if (!state.IsRunning)
                    {
                        return new CollectorActionResult(true, "System service is already stopped.");
                    }

                    var stop = RunProcess("sc.exe", ["stop", name], out var stopOut);
                    if (stop != 0)
                    {
                        return new CollectorActionResult(false, $"Could not stop service: {stopOut}");
                    }

                    WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceStopped, StateWaitTimeout);
                    return new CollectorActionResult(true, "System service stopped.");
                }

                case CollectorServiceAction.Uninstall:
                {
                    var state = WindowsServiceQuery.Query(name);
                    var (imagePath, _) = WindowsServiceQuery.ReadRegistryConfig(name);
                    var target = CollectorBinaryCheck.TryExtractExecutablePath(imagePath) ?? CollectorInstallPaths.WindowsSystemExecutable;
                    if (state.Exists)
                    {
                        if (state.IsRunning)
                        {
                            RunProcess("sc.exe", ["stop", name], out _);
                            WindowsServiceQuery.WaitForState(name, WindowsServiceQuery.ServiceStopped, StateWaitTimeout);
                        }

                        var del = RunProcess("sc.exe", ["delete", name], out var delOut);
                        if (del != 0)
                        {
                            return new CollectorActionResult(false, $"Could not delete service: {delOut}");
                        }
                    }

                    DeleteWithRetry(target);
                    return new CollectorActionResult(true, "System service removed. History and settings in %ProgramData%\\HELM were kept.");
                }

                default:
                    return new CollectorActionResult(false, $"Unsupported service action: {action}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new CollectorActionResult(false, ex.Message);
        }
    }

    [SupportedOSPlatform("linux")]
    private static CollectorActionResult RunLinux(CollectorServiceAction action, CollectorOptions options)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            return new CollectorActionResult(false, "Root permission is required to manage the system service.");
        }

        const string unitName = CollectorInstallPaths.LinuxServiceName;
        const string target = CollectorInstallPaths.LinuxSystemExecutable;
        const string unitPath = CollectorInstallPaths.LinuxSystemUnitPath;
        var source = options.SourcePath ?? Environment.ProcessPath;

        try
        {
            switch (action)
            {
                case CollectorServiceAction.Install:
                {
                    if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                    {
                        return new CollectorActionResult(false, "The source helm-collector executable was not found.");
                    }

                    if (RunProcess("getent", ["group", CollectorInstallPaths.LinuxSystemGroup], out _) != 0)
                    {
                        RunProcess("groupadd", ["--system", CollectorInstallPaths.LinuxSystemGroup], out _);
                    }

                    var addedGroup = false;
                    if (!string.IsNullOrWhiteSpace(options.ServiceUser) && options.ServiceUser != "root")
                    {
                        addedGroup = RunProcess("usermod", ["-aG", CollectorInstallPaths.LinuxSystemGroup, options.ServiceUser], out _) == 0;
                    }

                    RunProcess("systemctl", ["stop", unitName], out _);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    CopyWithRetry(source, target);
                    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    File.WriteAllText(unitPath, CollectorInstallPaths.LinuxSystemUnitContent(target, options.AcceptChanges));
                    File.SetUnixFileMode(unitPath, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead | UnixFileMode.OtherRead);

                    if (RunProcess("systemctl", ["daemon-reload"], out var reloadOut) != 0)
                    {
                        return new CollectorActionResult(false, $"systemctl daemon-reload failed: {reloadOut}");
                    }

                    if (RunProcess("systemctl", ["enable", "--now", unitName], out var enableOut) != 0)
                    {
                        return new CollectorActionResult(false, $"systemctl enable failed: {enableOut}");
                    }

                    var extra = addedGroup
                        ? $" Added {options.ServiceUser} to group '{CollectorInstallPaths.LinuxSystemGroup}' (log out and back in if connecting fails)."
                        : "";
                    return new CollectorActionResult(true, "System service installed and started." + extra);
                }

                case CollectorServiceAction.Update:
                {
                    if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                    {
                        return new CollectorActionResult(false, "The source helm-collector executable was not found.");
                    }

                    RunProcess("systemctl", ["stop", unitName], out _);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    CopyWithRetry(source, target);
                    File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    if (RunProcess("systemctl", ["start", unitName], out var startOut) != 0)
                    {
                        return new CollectorActionResult(false, $"Binary updated, but starting service failed: {startOut}");
                    }

                    return new CollectorActionResult(true, "System service updated and restarted.");
                }

                case CollectorServiceAction.Start:
                    return RunProcess("systemctl", ["start", unitName], out var stOut) == 0
                        ? new CollectorActionResult(true, "System service started.")
                        : new CollectorActionResult(false, $"Could not start service: {stOut}");

                case CollectorServiceAction.Stop:
                    return RunProcess("systemctl", ["stop", unitName], out var spOut) == 0
                        ? new CollectorActionResult(true, "System service stopped.")
                        : new CollectorActionResult(false, $"Could not stop service: {spOut}");

                case CollectorServiceAction.Uninstall:
                    RunProcess("systemctl", ["disable", "--now", unitName], out _);
                    DeleteWithRetry(unitPath);
                    DeleteWithRetry(target);
                    RunProcess("systemctl", ["daemon-reload"], out _);
                    return new CollectorActionResult(true, "System service removed. History and settings in /var/lib/helm and /etc/helm were kept.");

                default:
                    return new CollectorActionResult(false, $"Unsupported service action: {action}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new CollectorActionResult(false, ex.Message);
        }
    }

    private static void CopyWithRetry(string source, string target)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void DeleteWithRetry(string target)
    {
        if (!File.Exists(target))
        {
            return;
        }

        // If we are running from the exact installed binary being uninstalled, skip deleting ourselves while open.
        if (Environment.ProcessPath is { } self && string.Equals(Path.GetFullPath(self), Path.GetFullPath(target),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(target);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private static int RunProcess(string fileName, IReadOnlyList<string> args, out string output)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start);
        if (process is null)
        {
            output = $"Could not start {fileName}.";
            return -1;
        }

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(30_000);
        output = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        return process.ExitCode;
    }

    private static void WriteResult(string? resultFile, CollectorActionResult result)
    {
        if (string.IsNullOrWhiteSpace(resultFile))
        {
            return;
        }

        try
        {
            File.WriteAllLines(resultFile, [result.Succeeded ? "OK" : "ERR", result.Message]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}
