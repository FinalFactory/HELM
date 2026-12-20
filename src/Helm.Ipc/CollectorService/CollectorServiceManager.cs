using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Runtime.Settings;
using Microsoft.Win32;

namespace Helm.Ipc.CollectorService;

/// <summary>
/// Cross-platform manager for installing, updating, starting, stopping, and removing the background
/// <c>helm-collector</c> (both per-user session autostart and machine-wide system service).
/// </summary>
/// <remarks>
/// Session autostart runs directly with the current user's permissions. System service changes delegate to
/// <c>helm-collector --install-service | --update-service | --uninstall-service | --start-service | --stop-service</c>
/// elevated once (UAC on Windows, <c>pkexec</c> on Linux) so standalone releases need no external scripts.
/// </remarks>
public sealed class CollectorServiceManager : ICollectorServiceManager
{
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);

    private readonly Func<string?> _findBundled;

    public CollectorServiceManager(Func<string?>? findBundled = null)
    {
        _findBundled = findBundled ?? CollectorLaunch.FindExecutable;
    }

    public string? BundledExecutable => _findBundled();

    public CollectorInstallStatus GetStatus(CollectorInstallScope scope)
    {
        var bundled = BundledExecutable;
        if (OperatingSystem.IsWindows())
        {
            return scope == CollectorInstallScope.Session
                ? GetWindowsSessionStatus(bundled)
                : GetWindowsSystemStatus(bundled);
        }

        if (OperatingSystem.IsLinux())
        {
            return scope == CollectorInstallScope.Session
                ? GetLinuxSessionStatus(bundled)
                : GetLinuxSystemStatus(bundled);
        }

        if (OperatingSystem.IsMacOS())
        {
            return scope == CollectorInstallScope.Session
                ? GetMacOsSessionStatus(bundled)
                : GetMacOsSystemStatus(bundled);
        }

        return new CollectorInstallStatus(scope, false, false, false, false, null,
            "Service management is not supported on this platform.", CanManage: false);
    }

    public CollectorActionResult Run(CollectorInstallScope scope, CollectorServiceAction action, bool acceptChanges = true)
    {
        var bundled = BundledExecutable;
        if (action is CollectorServiceAction.Install or CollectorServiceAction.Update && bundled is null)
        {
            return new CollectorActionResult(false,
                $"Could not find {CollectorLaunch.ExecutableName} next to HELM. Publish or install both binaries together.");
        }

        if (OperatingSystem.IsWindows())
        {
            return scope == CollectorInstallScope.Session
                ? RunWindowsSession(action, bundled)
                : RunWindowsSystem(action, bundled, acceptChanges);
        }

        if (OperatingSystem.IsLinux())
        {
            return scope == CollectorInstallScope.Session
                ? RunLinuxSession(action, bundled)
                : RunLinuxSystem(action, bundled, acceptChanges);
        }

        if (OperatingSystem.IsMacOS())
        {
            return scope == CollectorInstallScope.Session
                ? RunMacOsSession(action, bundled)
                : RunMacOsSystem(action, bundled, acceptChanges);
        }

        return new CollectorActionResult(false, "Service management is not supported on this platform.");
    }

    // ---- Windows: Session (HKCU Run) ----

    [SupportedOSPlatform("windows")]
    private static CollectorInstallStatus GetWindowsSessionStatus(string? bundled)
    {
        string? command = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(CollectorInstallPaths.WindowsRunRegistryKey);
            command = key?.GetValue(CollectorInstallPaths.WindowsRunValueName) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Treated as not installed below.
        }

        var installedPath = CollectorBinaryCheck.TryExtractExecutablePath(command);
        var exists = installedPath is not null && File.Exists(installedPath);
        var isInstalled = command is not null && exists;
        var isRunning = isInstalled && IsWindowsSessionRunning(installedPath!);
        var isOutdated = isInstalled && bundled is not null && !CollectorBinaryCheck.AreSameBinary(installedPath, bundled);

        var detail = !isInstalled
            ? "Not installed. Copies helm-collector into your user folder and starts it at login (no admin required)."
            : isOutdated
                ? (isRunning ? "Running · update available from this HELM build." : "Stopped · update available from this HELM build.")
                : (isRunning ? "Running at login · up to date." : "Installed for login · currently stopped.");

        return new CollectorInstallStatus(CollectorInstallScope.Session, isInstalled, isRunning, isOutdated,
            AcceptsChanges: true, exists ? installedPath : null, detail, CanManage: true);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsSessionRunning(string installedPath)
    {
        if (CollectorProbe.TryGetWelcome(CollectorPaths.UserSocket, TimeSpan.FromMilliseconds(350)) is not null)
        {
            return true;
        }

        foreach (var process in Process.GetProcessesByName("helm-collector"))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, installedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Another user's or already-exited process.
                }
            }
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static CollectorActionResult RunWindowsSession(CollectorServiceAction action, string? bundled)
    {
        var target = CollectorInstallPaths.WindowsSessionExecutable;
        try
        {
            switch (action)
            {
                case CollectorServiceAction.Install:
                case CollectorServiceAction.Update:
                {
                    var dir = Path.GetDirectoryName(target)!;
                    Directory.CreateDirectory(dir);
                    StopWindowsProcessAt(target);
                    File.Copy(bundled!, target, overwrite: true);
                    using (var key = Registry.CurrentUser.CreateSubKey(CollectorInstallPaths.WindowsRunRegistryKey))
                    {
                        key.SetValue(CollectorInstallPaths.WindowsRunValueName, $"\"{target}\" --run-mode with-session");
                    }

                    using var started = CollectorLaunch.Start(target, RunMode.WithSession, CollectorPaths.UserSocket,
                        parentProcessId: null, out var startError);
                    if (started is null)
                    {
                        return new CollectorActionResult(false,
                            $"Autostart registered, but starting failed: {startError}");
                    }

                    return new CollectorActionResult(true, action == CollectorServiceAction.Update
                        ? "Login collector updated and restarted."
                        : "Login collector installed and started.");
                }
                case CollectorServiceAction.Start:
                {
                    if (!File.Exists(target))
                    {
                        return new CollectorActionResult(false, "Login collector is not installed.");
                    }

                    using var started = CollectorLaunch.Start(target, RunMode.WithSession, CollectorPaths.UserSocket,
                        parentProcessId: null, out var startError);
                    return started is not null
                        ? new CollectorActionResult(true, "Login collector started.")
                        : new CollectorActionResult(false, startError ?? "Could not start the login collector.");
                }
                case CollectorServiceAction.Stop:
                    StopWindowsProcessAt(target);
                    return new CollectorActionResult(true, "Login collector stopped.");
                case CollectorServiceAction.Uninstall:
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(CollectorInstallPaths.WindowsRunRegistryKey, writable: true))
                    {
                        key?.DeleteValue(CollectorInstallPaths.WindowsRunValueName, throwOnMissingValue: false);
                    }

                    StopWindowsProcessAt(target);
                    if (File.Exists(target))
                    {
                        File.Delete(target);
                    }

                    return new CollectorActionResult(true, "Login autostart removed. History and settings were kept.");
                }
                default:
                    return new CollectorActionResult(false, $"Unknown action {action}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new CollectorActionResult(false, ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void StopWindowsProcessAt(string targetPath)
    {
        foreach (var process in Process.GetProcessesByName("helm-collector"))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill(entireProcessTree: false);
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Already exited or inaccessible.
                }
            }
        }
    }

    // ---- Windows: System service (elevated via helm-collector.exe --*-service) ----

    [SupportedOSPlatform("windows")]
    private static CollectorInstallStatus GetWindowsSystemStatus(string? bundled)
    {
        var state = WindowsServiceQuery.Query(CollectorInstallPaths.WindowsServiceName);
        if (!state.Exists)
        {
            return new CollectorInstallStatus(CollectorInstallScope.System, false, false, false, false, null,
                "Not installed. Runs as a Windows service (LocalSystem) for 24h history and per-app network traffic without UAC on launch.",
                CanManage: true);
        }

        var (imagePath, account) = WindowsServiceQuery.ReadRegistryConfig(CollectorInstallPaths.WindowsServiceName);
        var installedPath = CollectorBinaryCheck.TryExtractExecutablePath(imagePath) ?? CollectorInstallPaths.WindowsSystemExecutable;
        var acceptsChanges = CollectorBinaryCheck.HasAcceptChangesFlag(imagePath);
        var isOutdated = bundled is not null && !CollectorBinaryCheck.AreSameBinary(installedPath, bundled);
        var accountLabel = string.IsNullOrWhiteSpace(account) ? "LocalSystem" : account;
        var modeLabel = acceptsChanges ? "accepts UI changes" : "read-only";
        var runText = state.IsRunning ? $"Running ({accountLabel}, {modeLabel})" : $"Stopped ({accountLabel}, {modeLabel})";
        var detail = isOutdated ? runText + " · update available from this HELM build." : runText + " · up to date.";

        return new CollectorInstallStatus(CollectorInstallScope.System, true, state.IsRunning, isOutdated,
            acceptsChanges, installedPath, detail, CanManage: true);
    }

    [SupportedOSPlatform("windows")]
    private static CollectorActionResult RunWindowsSystem(CollectorServiceAction action, string? bundled, bool acceptChanges)
    {
        var runner = bundled ?? (File.Exists(CollectorInstallPaths.WindowsSystemExecutable)
            ? CollectorInstallPaths.WindowsSystemExecutable
            : null);
        if (runner is null)
        {
            return new CollectorActionResult(false,
                $"Could not find {CollectorLaunch.ExecutableName} to manage the service.");
        }

        var resultFile = Path.Combine(Path.GetTempPath(), $"helm-service-{Guid.NewGuid():N}.txt");
        var args = BuildServiceCliArguments(action, bundled, acceptChanges, resultFile, linuxUser: null);
        try
        {
            var start = new ProcessStartInfo(runner)
            {
                Arguments = string.Join(' ', args.Select(CollectorBinaryCheck.QuoteWindowsArgument)),
                UseShellExecute = true,
                Verb = Environment.IsPrivilegedProcess ? "" : "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var process = Process.Start(start);
            if (process is null)
            {
                return new CollectorActionResult(false, "Could not start the elevated service helper.");
            }

            if (!process.WaitForExit((int)CommandTimeout.TotalMilliseconds))
            {
                return new CollectorActionResult(false, "The service operation timed out.");
            }

            return ReadResultFile(resultFile, process.ExitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new CollectorActionResult(false, "Administrator permission was cancelled.", Cancelled: true);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new CollectorActionResult(false, ex.Message);
        }
        finally
        {
            TryDeleteFile(resultFile);
        }
    }

    // ---- Linux: Session (systemd --user) & System (systemd via pkexec) ----

    [SupportedOSPlatform("linux")]
    private static CollectorInstallStatus GetLinuxSessionStatus(string? bundled)
    {
        var unit = CollectorInstallPaths.LinuxSessionUnitPath;
        var exe = CollectorInstallPaths.LinuxSessionExecutable;
        var installed = File.Exists(unit) && File.Exists(exe);
        var running = installed && RunCommand("systemctl", ["--user", "is-active", "--quiet", CollectorInstallPaths.LinuxServiceName], out _).ExitCode == 0;
        var outdated = installed && bundled is not null && !CollectorBinaryCheck.AreSameBinary(exe, bundled);
        var detail = !installed
            ? "Not installed. Installs a systemd user service that runs while you are logged in (no root required)."
            : outdated
                ? (running ? "Running (systemd user) · update available." : "Stopped (systemd user) · update available.")
                : (running ? "Running (systemd user) · up to date." : "Installed (systemd user) · currently stopped.");

        return new CollectorInstallStatus(CollectorInstallScope.Session, installed, running, outdated,
            AcceptsChanges: true, installed ? exe : null, detail, CanManage: true);
    }

    [SupportedOSPlatform("linux")]
    private static CollectorActionResult RunLinuxSession(CollectorServiceAction action, string? bundled)
    {
        var exe = CollectorInstallPaths.LinuxSessionExecutable;
        var unit = CollectorInstallPaths.LinuxSessionUnitPath;
        try
        {
            switch (action)
            {
                case CollectorServiceAction.Install:
                case CollectorServiceAction.Update:
                    Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
                    Directory.CreateDirectory(Path.GetDirectoryName(unit)!);
                    if (action == CollectorServiceAction.Update)
                    {
                        RunCommand("systemctl", ["--user", "stop", CollectorInstallPaths.LinuxServiceName], out _);
                    }

                    File.Copy(bundled!, exe, overwrite: true);
                    File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    File.WriteAllText(unit, CollectorInstallPaths.LinuxUserUnitContent(exe));
                    var reload = RunCommand("systemctl", ["--user", "daemon-reload"], out var reloadOut);
                    if (reload.ExitCode != 0)
                    {
                        return new CollectorActionResult(false, $"systemctl --user daemon-reload failed: {reloadOut}");
                    }

                    var enable = RunCommand("systemctl", ["--user", "enable", "--now", CollectorInstallPaths.LinuxServiceName], out var enableOut);
                    if (enable.ExitCode != 0)
                    {
                        return new CollectorActionResult(false, $"systemctl --user enable failed: {enableOut}");
                    }

                    return new CollectorActionResult(true, action == CollectorServiceAction.Update
                        ? "Session service updated and restarted."
                        : "Session service installed and started.");

                case CollectorServiceAction.Start:
                {
                    var res = RunCommand("systemctl", ["--user", "start", CollectorInstallPaths.LinuxServiceName], out var output);
                    return res.ExitCode == 0
                        ? new CollectorActionResult(true, "Session service started.")
                        : new CollectorActionResult(false, $"Could not start session service: {output}");
                }
                case CollectorServiceAction.Stop:
                {
                    var res = RunCommand("systemctl", ["--user", "stop", CollectorInstallPaths.LinuxServiceName], out var output);
                    return res.ExitCode == 0
                        ? new CollectorActionResult(true, "Session service stopped.")
                        : new CollectorActionResult(false, $"Could not stop session service: {output}");
                }
                case CollectorServiceAction.Uninstall:
                    RunCommand("systemctl", ["--user", "disable", "--now", CollectorInstallPaths.LinuxServiceName], out _);
                    TryDeleteFile(unit);
                    TryDeleteFile(exe);
                    RunCommand("systemctl", ["--user", "daemon-reload"], out _);
                    return new CollectorActionResult(true, "Session service removed. History and settings were kept.");
                default:
                    return new CollectorActionResult(false, $"Unknown action {action}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new CollectorActionResult(false, ex.Message);
        }
    }

    [SupportedOSPlatform("linux")]
    private static CollectorInstallStatus GetLinuxSystemStatus(string? bundled)
    {
        var unit = CollectorInstallPaths.LinuxSystemUnitPath;
        var exe = CollectorInstallPaths.LinuxSystemExecutable;
        var installed = File.Exists(unit) && File.Exists(exe);
        var running = installed && RunCommand("systemctl", ["is-active", "--quiet", CollectorInstallPaths.LinuxServiceName], out _).ExitCode == 0;
        var acceptsChanges = false;
        if (installed)
        {
            try
            {
                acceptsChanges = CollectorBinaryCheck.HasAcceptChangesFlag(File.ReadAllText(unit));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep false.
            }
        }

        var outdated = installed && bundled is not null && !CollectorBinaryCheck.AreSameBinary(exe, bundled);
        var mode = acceptsChanges ? "accepts UI changes" : "read-only";
        var detail = !installed
            ? "Not installed. Installs a systemd system service (/opt/helm/helm-collector, group helm) via administrator prompt."
            : outdated
                ? (running ? $"Running ({mode}) · update available." : $"Stopped ({mode}) · update available.")
                : (running ? $"Running ({mode}) · up to date." : $"Installed ({mode}) · currently stopped.");

        return new CollectorInstallStatus(CollectorInstallScope.System, installed, running, outdated,
            acceptsChanges, installed ? exe : null, detail, CanManage: true);
    }

    [SupportedOSPlatform("linux")]
    private static CollectorActionResult RunLinuxSystem(CollectorServiceAction action, string? bundled, bool acceptChanges)
    {
        var runner = bundled ?? (File.Exists(CollectorInstallPaths.LinuxSystemExecutable)
            ? CollectorInstallPaths.LinuxSystemExecutable
            : null);
        if (runner is null)
        {
            return new CollectorActionResult(false,
                $"Could not find {CollectorLaunch.ExecutableName} to manage the service.");
        }

        var resultFile = Path.Combine(Path.GetTempPath(), $"helm-service-{Guid.NewGuid():N}.txt");
        var args = BuildServiceCliArguments(action, bundled, acceptChanges, resultFile, Environment.UserName);
        try
        {
            var (exitCode, output) = Environment.IsPrivilegedProcess
                ? RunCommand(runner, args, out var text) is var r ? (r.ExitCode, text) : (1, "")
                : RunCommand("pkexec", [runner, .. args], out var pkText) is var p ? (p.ExitCode, pkText) : (1, "");

            if (exitCode is 126 or 127 && !File.Exists(resultFile))
            {
                return new CollectorActionResult(false,
                    exitCode == 126 ? "Administrator permission was cancelled." : "pkexec is not available; run packaging/linux/install.sh system with sudo.",
                    Cancelled: exitCode == 126);
            }

            return ReadResultFile(resultFile, exitCode, output);
        }
        finally
        {
            TryDeleteFile(resultFile);
        }
    }

    // ---- macOS: Session (LaunchAgent) & System (LaunchDaemon) ----

    [SupportedOSPlatform("macos")]
    private static CollectorInstallStatus GetMacOsSessionStatus(string? bundled)
    {
        var plist = CollectorInstallPaths.MacOsSessionPlistPath;
        var exe = CollectorInstallPaths.MacOsSessionExecutable;
        var installed = File.Exists(plist) && File.Exists(exe);
        var running = installed && CollectorProbe.TryGetWelcome(CollectorPaths.UserSocket, TimeSpan.FromMilliseconds(350)) is not null;
        var outdated = installed && bundled is not null && !CollectorBinaryCheck.AreSameBinary(exe, bundled);
        var detail = !installed
            ? "Not installed. Installs a LaunchAgent for your login session."
            : outdated
                ? (running ? "Running (LaunchAgent) · update available." : "Stopped (LaunchAgent) · update available.")
                : (running ? "Running (LaunchAgent) · up to date." : "Installed (LaunchAgent) · currently stopped.");

        return new CollectorInstallStatus(CollectorInstallScope.Session, installed, running, outdated,
            AcceptsChanges: true, installed ? exe : null, detail, CanManage: true);
    }

    [SupportedOSPlatform("macos")]
    private static CollectorActionResult RunMacOsSession(CollectorServiceAction action, string? bundled)
    {
        var plist = CollectorInstallPaths.MacOsSessionPlistPath;
        var exe = CollectorInstallPaths.MacOsSessionExecutable;
        var uid = RunCommand("id", ["-u"], out var uidOut).ExitCode == 0 ? uidOut.Trim() : "";
        var domain = $"gui/{uid}";
        var serviceTarget = $"{domain}/{CollectorInstallPaths.MacOsLabel}";
        try
        {
            switch (action)
            {
                case CollectorServiceAction.Install:
                case CollectorServiceAction.Update:
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
                    Directory.CreateDirectory(Path.GetDirectoryName(plist)!);
                    RunCommand("launchctl", ["bootout", serviceTarget], out _);
                    File.Copy(bundled!, exe, overwrite: true);
                    File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    File.WriteAllText(plist, CollectorInstallPaths.MacOsAgentPlistContent(exe));
                    var res = RunCommand("launchctl", ["bootstrap", domain, plist], out var output);
                    return res.ExitCode == 0
                        ? new CollectorActionResult(true, action == CollectorServiceAction.Update
                            ? "LaunchAgent updated and restarted."
                            : "LaunchAgent installed and started.")
                        : new CollectorActionResult(false, $"launchctl bootstrap failed: {output}");
                }

                case CollectorServiceAction.Start:
                {
                    var res = RunCommand("launchctl", ["bootstrap", domain, plist], out var output);
                    return res.ExitCode == 0
                        ? new CollectorActionResult(true, "LaunchAgent started.")
                        : new CollectorActionResult(false, $"Could not start LaunchAgent: {output}");
                }
                case CollectorServiceAction.Stop:
                    RunCommand("launchctl", ["bootout", serviceTarget], out _);
                    return new CollectorActionResult(true, "LaunchAgent stopped.");

                case CollectorServiceAction.Uninstall:
                    RunCommand("launchctl", ["bootout", serviceTarget], out _);
                    TryDeleteFile(plist);
                    TryDeleteFile(exe);
                    return new CollectorActionResult(true, "LaunchAgent removed. History and settings were kept.");
                default:
                    return new CollectorActionResult(false, $"Unknown action {action}.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new CollectorActionResult(false, ex.Message);
        }
    }

    [SupportedOSPlatform("macos")]
    private static CollectorInstallStatus GetMacOsSystemStatus(string? bundled)
    {
        var plist = CollectorInstallPaths.MacOsSystemPlistPath;
        var exe = CollectorInstallPaths.MacOsSystemExecutable;
        var installed = File.Exists(plist) && File.Exists(exe);
        var running = installed && CollectorProbe.TryGetWelcome(CollectorPaths.SystemSocket, TimeSpan.FromMilliseconds(350)) is not null;
        var outdated = installed && bundled is not null && !CollectorBinaryCheck.AreSameBinary(exe, bundled);
        var detail = !installed
            ? "Not installed. Use sudo packaging/macos/install.sh system to install the LaunchDaemon."
            : outdated
                ? "Installed (LaunchDaemon) · update available (run sudo packaging/macos/install.sh system)."
                : (running ? "Running (LaunchDaemon) · up to date." : "Installed (LaunchDaemon) · currently stopped.");

        return new CollectorInstallStatus(CollectorInstallScope.System, installed, running, outdated,
            AcceptsChanges: false, installed ? exe : null, detail, CanManage: Environment.IsPrivilegedProcess);
    }

    [SupportedOSPlatform("macos")]
    private static CollectorActionResult RunMacOsSystem(CollectorServiceAction action, string? bundled, bool acceptChanges)
    {
        if (!Environment.IsPrivilegedProcess)
        {
            return new CollectorActionResult(false,
                "Managing the macOS system LaunchDaemon requires root (sudo packaging/macos/install.sh system).");
        }

        var runner = bundled ?? (File.Exists(CollectorInstallPaths.MacOsSystemExecutable)
            ? CollectorInstallPaths.MacOsSystemExecutable
            : null);
        if (runner is null)
        {
            return new CollectorActionResult(false, $"Could not find {CollectorLaunch.ExecutableName}.");
        }

        var resultFile = Path.Combine(Path.GetTempPath(), $"helm-service-{Guid.NewGuid():N}.txt");
        var args = BuildServiceCliArguments(action, bundled, acceptChanges, resultFile, Environment.UserName);
        try
        {
            var res = RunCommand(runner, args, out var output);
            return ReadResultFile(resultFile, res.ExitCode, output);
        }
        finally
        {
            TryDeleteFile(resultFile);
        }
    }

    // ---- Shared helpers ----

    internal static IReadOnlyList<string> BuildServiceCliArguments(CollectorServiceAction action, string? sourceExecutable,
        bool acceptChanges, string resultFile, string? linuxUser)
    {
        var args = new List<string>
        {
            action switch
            {
                CollectorServiceAction.Install => "--install-service",
                CollectorServiceAction.Update => "--update-service",
                CollectorServiceAction.Uninstall => "--uninstall-service",
                CollectorServiceAction.Start => "--start-service",
                CollectorServiceAction.Stop => "--stop-service",
                _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
            },
        };

        if (action is CollectorServiceAction.Install or CollectorServiceAction.Update &&
            !string.IsNullOrWhiteSpace(sourceExecutable))
        {
            args.Add("--source");
            args.Add(sourceExecutable);
        }

        if (action == CollectorServiceAction.Install && acceptChanges)
        {
            args.Add("--accept-changes");
        }

        if (action == CollectorServiceAction.Install && !string.IsNullOrWhiteSpace(linuxUser))
        {
            args.Add("--service-user");
            args.Add(linuxUser);
        }

        args.Add("--result-file");
        args.Add(resultFile);
        return args;
    }

    private static CollectorActionResult ReadResultFile(string resultFile, int exitCode, string? fallbackOutput = null)
    {
        if (File.Exists(resultFile))
        {
            try
            {
                var lines = File.ReadAllLines(resultFile);
                if (lines.Length >= 2)
                {
                    var ok = string.Equals(lines[0], "OK", StringComparison.Ordinal);
                    return new CollectorActionResult(ok, string.Join(" ", lines.Skip(1)).Trim());
                }
            }
            catch (IOException)
            {
                // Fall back to exit code below.
            }
        }

        if (exitCode == 0)
        {
            return new CollectorActionResult(true, "Done.");
        }

        var detail = string.IsNullOrWhiteSpace(fallbackOutput)
            ? $"Service command exited with code {exitCode}."
            : fallbackOutput.Trim();
        return new CollectorActionResult(false, detail);
    }

    private static (int ExitCode, bool TimedOut) RunCommand(string fileName, IReadOnlyList<string> arguments, out string output)
    {
        try
        {
            var start = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in arguments)
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start);
            if (process is null)
            {
                output = $"Could not start {fileName}.";
                return (-1, false);
            }

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit((int)CommandTimeout.TotalMilliseconds))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                output = $"{fileName} timed out.";
                return (-1, true);
            }

            output = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            return (process.ExitCode, false);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            output = ex.Message;
            return (-1, false);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}
