using System.Runtime.Versioning;
using Helm.Runtime;

namespace Helm.Ipc.CollectorService;

/// <summary>Which background installation of <c>helm-collector</c> is being inspected or managed.</summary>
public enum CollectorInstallScope
{
    /// <summary>"From login": per-user autostart (HKCU Run, systemd user unit, LaunchAgent). Needs no elevation.</summary>
    Session,

    /// <summary>"Always on": machine-wide service (Windows service, systemd system unit, LaunchDaemon).</summary>
    System,
}

/// <summary>Action that <see cref="ICollectorServiceManager.Run"/> performs on an installation.</summary>
public enum CollectorServiceAction
{
    Install,
    Update,
    Uninstall,
    Start,
    Stop,
}

/// <summary>Current state of one background collector installation on this machine.</summary>
/// <param name="Scope">Session autostart or system service.</param>
/// <param name="IsInstalled">True when the service/autostart registration exists.</param>
/// <param name="IsRunning">True when the installed collector is currently running.</param>
/// <param name="IsOutdated">
/// True when the installed binary differs from the <c>helm-collector</c> next to the running app (update available).
/// </param>
/// <param name="AcceptsChanges">
/// For a system service: whether its registration includes <c>--accept-changes</c>. Always true for session installs.
/// </param>
/// <param name="InstalledPath">Executable path of the installed collector, or null when not installed.</param>
/// <param name="Detail">Calm one-line explanation for the UI.</param>
/// <param name="CanManage">False when this platform or environment cannot manage this scope from the UI.</param>
public sealed record CollectorInstallStatus(
    CollectorInstallScope Scope,
    bool IsInstalled,
    bool IsRunning,
    bool IsOutdated,
    bool AcceptsChanges,
    string? InstalledPath,
    string Detail,
    bool CanManage = true);

/// <summary>Outcome of an install, update, start, stop, or uninstall action.</summary>
public sealed record CollectorActionResult(bool Succeeded, string Message, bool Cancelled = false);

/// <summary>Queries and manages the background <c>helm-collector</c> autostart and system service.</summary>
public interface ICollectorServiceManager
{
    /// <summary>Path to the <c>helm-collector</c> shipped next to the app, or null when missing.</summary>
    string? BundledExecutable { get; }

    /// <summary>Inspects whether <paramref name="scope"/> is installed, running, and up to date.</summary>
    CollectorInstallStatus GetStatus(CollectorInstallScope scope);

    /// <summary>Installs, updates, starts, stops, or removes <paramref name="scope"/>.</summary>
    /// <param name="acceptChanges">For <see cref="CollectorInstallScope.System"/> installs: pass <c>--accept-changes</c>.</param>
    CollectorActionResult Run(CollectorInstallScope scope, CollectorServiceAction action, bool acceptChanges = true);
}

/// <summary>
/// Standard installation paths for <c>helm-collector</c>, matching <c>packaging/</c>. One source of truth for both
/// the UI (<see cref="CollectorServiceManager"/>) and the elevated installer inside <c>helm-collector</c>.
/// </summary>
public static class CollectorInstallPaths
{
    public const string WindowsServiceName = "helm-collector";
    public const string WindowsRunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string WindowsRunValueName = "HELM collector";
    public const string LinuxServiceName = "helm-collector.service";
    public const string LinuxSystemGroup = "helm";
    public const string MacOsLabel = "de.finalfactory.helm.collector";

    [SupportedOSPlatform("windows")]
    public static string WindowsSessionExecutable => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "HELM", "helm-collector.exe");

    [SupportedOSPlatform("windows")]
    public static string WindowsSystemExecutable => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "HELM", "helm-collector.exe");

    [SupportedOSPlatform("linux")]
    public static string LinuxSessionExecutable => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "lib", "helm", "helm-collector");

    [SupportedOSPlatform("linux")]
    public static string LinuxSessionUnitPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config", "systemd", "user", LinuxServiceName);

    public const string LinuxSystemExecutable = "/opt/helm/helm-collector";
    public const string LinuxSystemUnitPath = "/etc/systemd/system/" + LinuxServiceName;

    [SupportedOSPlatform("macos")]
    public static string MacOsSessionExecutable => Path.Combine(
        HelmPaths.StateDirectory, "bin", "helm-collector");

    [SupportedOSPlatform("macos")]
    public static string MacOsSessionPlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", MacOsLabel + ".plist");

    public const string MacOsSystemExecutable = "/usr/local/lib/helm/helm-collector";
    public const string MacOsSystemPlistPath = "/Library/LaunchDaemons/" + MacOsLabel + ".plist";

    /// <summary>Systemd user unit for "with session" mode, matching <c>packaging/linux/helm-collector.user.service</c>.</summary>
    public static string LinuxUserUnitContent(string executablePath) =>
        $"""
        [Unit]
        Description=HELM collector (with session)

        [Service]
        Type=simple
        ExecStart={executablePath} --run-mode with-session
        KillSignal=SIGTERM
        TimeoutStopSec=15
        Restart=on-failure
        RestartSec=5
        Nice=10
        IOSchedulingClass=idle

        [Install]
        WantedBy=default.target
        """;

    /// <summary>Hardened systemd system unit for "always on" mode, matching <c>packaging/linux/helm-collector.service</c>.</summary>
    public static string LinuxSystemUnitContent(string executablePath, bool acceptChanges)
    {
        var extra = acceptChanges ? " --accept-changes" : "";
        return $"""
            [Unit]
            Description=HELM collector (always on)
            After=local-fs.target

            [Service]
            Type=simple
            ExecStart={executablePath} --run-mode always-on{extra}
            KillSignal=SIGTERM
            TimeoutStopSec=15
            Restart=on-failure
            RestartSec=5
            Group={LinuxSystemGroup}
            UMask=0027
            RuntimeDirectory=helm
            RuntimeDirectoryMode=0750
            StateDirectory=helm
            StateDirectoryMode=0750
            ConfigurationDirectory=helm
            ConfigurationDirectoryMode=0750
            Nice=10
            IOSchedulingClass=idle
            NoNewPrivileges=yes
            ProtectSystem=strict
            ReadWritePaths=/var/lib/helm /run/helm /etc/helm
            ProtectHome=yes
            PrivateTmp=yes
            ProtectClock=yes
            ProtectHostname=yes
            RestrictAddressFamilies=AF_UNIX AF_NETLINK
            LockPersonality=yes

            [Install]
            WantedBy=multi-user.target
            """;
    }

    /// <summary>macOS LaunchAgent plist for "with session" mode.</summary>
    public static string MacOsAgentPlistContent(string executablePath) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
            <key>Label</key>
            <string>{MacOsLabel}</string>
            <key>ProgramArguments</key>
            <array>
                <string>{executablePath}</string>
                <string>--run-mode</string>
                <string>with-session</string>
            </array>
            <key>RunAtLoad</key>
            <true/>
            <key>KeepAlive</key>
            <dict>
                <key>SuccessfulExit</key>
                <false/>
            </dict>
            <key>ProcessType</key>
            <string>Background</string>
        </dict>
        </plist>
        """;
}
