using Helm.Core.Diagnosis;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.SystemInfo;

namespace Helm.App.DesignData;

/// <summary>
/// Fixed demo data for the System and Analyze views (<c>--demo</c>, previews, tests): modules, services, startup
/// programs, logged-on users and a few recorded incidents, relative to the session's start. Windows-flavoured on
/// Windows, systemd-flavoured elsewhere, so the lists look like the machine they run on.
/// </summary>
internal static class DemoSystem
{
    public static IReadOnlyList<ModuleInfo> ModuleInfos { get; } =
    [
        new(ModuleInfo.StandardIds.Cpu, "Processor", "Utilization, clocks and temperatures of every core.",
            Cost: "~0.2 MiB"),
        new(ModuleInfo.StandardIds.Memory, "Memory", "Used, available, committed and paged memory."),
        new(ModuleInfo.StandardIds.Disk, "Disks", "Read and write rates and active time of every disk."),
        new(ModuleInfo.StandardIds.Network, "Network", "Throughput of every interface."),
        new("nvml", "NVIDIA GPUs (NVML)",
            "Utilization, memory, power, clocks and fans of NVIDIA GPUs through the driver's NVML library.",
            RequiresRestartToUnload: true, Cost: "~14 MiB memory"),
        new("sensors", "Hardware monitors", "Mainboard temperatures and fans where the platform exposes them.",
            DefaultEnabled: false, Cost: "~1 MiB"),
    ];

    /// <summary>Provider names per module id, as the Modules page matches them with provider statuses.</summary>
    public static IReadOnlyList<string> ProviderNamesOf(string moduleId, string demoProvider) =>
        moduleId == ModuleInfo.StandardIds.Cpu ? [demoProvider] : [];

    public static List<ServiceInfo> Services(bool windows) => windows
        ?
        [
            Service("Audiosrv", "Windows Audio", "Manages audio for Windows-based programs.", ServiceState.Running,
                ServiceStartMode.Automatic, 2184, @"NT AUTHORITY\LocalService",
                @"C:\Windows\System32\svchost.exe -k LocalServiceNetworkRestricted -p"),
            Service("BITS", "Background Intelligent Transfer Service",
                "Transfers files in the background using idle network bandwidth.", ServiceState.Stopped,
                ServiceStartMode.Manual, null, "LocalSystem", @"C:\Windows\System32\svchost.exe -k netsvcs -p"),
            Service("Dhcp", "DHCP Client", "Registers and updates IP addresses and DNS records for this computer.",
                ServiceState.Running, ServiceStartMode.Automatic, 1528, @"NT AUTHORITY\LocalService",
                @"C:\Windows\system32\svchost.exe -k LocalServiceNetworkRestricted -p"),
            Service("Dnscache", "DNS Client", "Caches Domain Name System (DNS) names.", ServiceState.Running,
                ServiceStartMode.Automatic, 2012, @"NT AUTHORITY\NetworkService",
                @"C:\Windows\system32\svchost.exe -k NetworkService -p"),
            Service("com.docker.service", "Docker Desktop Service", "Runs the Docker Desktop backend.",
                ServiceState.Failed, ServiceStartMode.Automatic, null, "LocalSystem",
                @"""C:\Program Files\Docker\Docker\com.docker.service"""),
            Service("helm-collector", "HELM collector",
                "Samples sensors and keeps the history while no HELM window is open.", ServiceState.Stopped,
                ServiceStartMode.Manual, null, "LocalSystem", @"""C:\Program Files\HELM\helm-collector.exe"" --service"),
            Service("MpsSvc", "Windows Defender Firewall", "Helps protect the computer from unauthorized access.",
                ServiceState.Running, ServiceStartMode.Automatic, 3540, @"NT AUTHORITY\LocalService",
                @"C:\Windows\system32\svchost.exe -k LocalServiceNoNetworkFirewall -p"),
            Service("NVDisplay.ContainerLocalSystem", "NVIDIA Display Container LS",
                "Container service for NVIDIA root features.", ServiceState.Running, ServiceStartMode.Automatic, 4220,
                "LocalSystem", @"""C:\Windows\System32\DriverStore\FileRepository\nv_dispi.inf_amd64\Display.NvContainer\NVDisplay.Container.exe"" -s NVDisplay.ContainerLocalSystem"),
            Service("Spooler", "Print Spooler", "Spools print jobs and handles interaction with the printer.",
                ServiceState.Running, ServiceStartMode.Automatic, 3112, "LocalSystem",
                @"C:\Windows\System32\spoolsv.exe"),
            Service("sshd", "OpenSSH SSH Server", "SSH protocol based service to provide secure remote access.",
                ServiceState.Stopped, ServiceStartMode.Disabled, null, "LocalSystem",
                @"C:\Windows\System32\OpenSSH\sshd.exe"),
            Service("TrustedInstaller", "Windows Modules Installer",
                "Enables installation, modification and removal of Windows updates and optional components.",
                ServiceState.Stopped, ServiceStartMode.Manual, null, "localSystem",
                @"C:\Windows\servicing\TrustedInstaller.exe"),
            Service("W32Time", "Windows Time", "Maintains date and time synchronization.", ServiceState.Running,
                ServiceStartMode.Manual, 1876, @"NT AUTHORITY\LocalService",
                @"C:\Windows\system32\svchost.exe -k LocalService"),
            Service("WSearch", "Windows Search", "Provides content indexing and property caching.",
                ServiceState.Running, ServiceStartMode.AutomaticDelayed, 7420, "LocalSystem",
                @"C:\Windows\system32\SearchIndexer.exe /Embedding"),
            Service("wuauserv", "Windows Update",
                "Enables the detection, download and installation of updates for Windows and other programs.",
                ServiceState.Stopping, ServiceStartMode.Manual, 6012, "LocalSystem",
                @"C:\Windows\system32\svchost.exe -k netsvcs -p"),
        ]
        :
        [
            Service("NetworkManager.service", "Network Manager", null, ServiceState.Running,
                ServiceStartMode.Automatic, 904, "root", "/usr/sbin/NetworkManager --no-daemon"),
            Service("bluetooth.service", "Bluetooth service", null, ServiceState.Running, ServiceStartMode.Automatic,
                1108, "root", "/usr/libexec/bluetooth/bluetoothd"),
            Service("cups.service", "CUPS Scheduler", null, ServiceState.Stopped, ServiceStartMode.Manual, null,
                "root", "/usr/sbin/cupsd -l"),
            Service("docker.service", "Docker Application Container Engine", null, ServiceState.Failed,
                ServiceStartMode.Automatic, null, "root", "/usr/bin/dockerd -H fd://"),
            Service("firewalld.service", "firewalld - dynamic firewall daemon", null, ServiceState.Running,
                ServiceStartMode.Automatic, 812, "root", "/usr/sbin/firewalld --nofork --nopid"),
            Service("helm-collector.service", "HELM collector",
                "Samples sensors and keeps the history while no HELM window is open.", ServiceState.Stopped,
                ServiceStartMode.Manual, null, "root", "/opt/helm/helm-collector --service"),
            Service("sshd.service", "OpenSSH server daemon", null, ServiceState.Running, ServiceStartMode.Automatic,
                1012, "root", "/usr/sbin/sshd -D"),
            Service("systemd-journald.service", "Journal Service", null, ServiceState.Running,
                ServiceStartMode.Manual, 512, "root", "/usr/lib/systemd/systemd-journald"),
            Service("systemd-timesyncd.service", "Network Time Synchronization", null, ServiceState.Running,
                ServiceStartMode.Automatic, 640, "systemd-timesync", "/usr/lib/systemd/systemd-timesyncd"),
            Service("upower.service", "Daemon for power management", null, ServiceState.Running,
                ServiceStartMode.Manual, 1490, "root", "/usr/libexec/upowerd"),
            Service("packagekit.service", "PackageKit Daemon", null, ServiceState.Stopping, ServiceStartMode.Manual,
                2290, "root", "/usr/libexec/packagekitd"),
        ];

    /// <summary>The firewall refuses to be stopped in the demo, so the failure message can be seen.</summary>
    public static bool IsProtected(string name) => name is "MpsSvc" or "firewalld.service";

    public static IReadOnlyList<StartupItem> StartupItems(bool windows) => windows
        ?
        [
            new("SecurityHealth", @"%windir%\system32\SecurityHealthSystray.exe",
                @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", StartupScope.Machine, true),
            new("RtkAudUService", @"""C:\Windows\System32\DriverStore\FileRepository\realtekservice.inf_amd64\RtkAudUService64.exe"" -background",
                @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", StartupScope.Machine, true),
            new("OneDrive", @"""C:\Program Files\Microsoft OneDrive\OneDrive.exe"" /background",
                @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", StartupScope.User, true),
            new("Steam", @"""C:\Program Files (x86)\Steam\steam.exe"" -silent",
                @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", StartupScope.User, false),
            new("Discord", @"C:\Users\demo\AppData\Local\Discord\Update.exe --processStart Discord.exe",
                @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", StartupScope.User, false),
            new("HELM", @"""C:\Program Files\HELM\helm.exe"" --minimized", "Startup folder (user)",
                StartupScope.User, true),
            new("Docker Desktop", @"""C:\Program Files\Docker\Docker\Docker Desktop.exe"" -Autostart",
                @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", StartupScope.User, true),
        ]
        :
        [
            new("HELM", "/opt/helm/helm --minimized", "~/.config/autostart/helm.desktop", StartupScope.User, true),
            new("Nextcloud", "/usr/bin/nextcloud --background", "~/.config/autostart/com.nextcloud.desktopclient.desktop",
                StartupScope.User, true),
            new("Steam", "/usr/bin/steam -silent %U", "~/.config/autostart/steam.desktop", StartupScope.User, false),
            new("Discord", "/usr/bin/discord --start-minimized", "~/.config/autostart/discord.desktop",
                StartupScope.User, false),
            new("Print queue applet", "system-config-printer-applet", "/etc/xdg/autostart/print-applet.desktop",
                StartupScope.Machine, true),
            new("Bluetooth", "blueman-applet", "/etc/xdg/autostart/blueman.desktop", StartupScope.Machine, true),
        ];

    public static IReadOnlyList<UserSession> Users(bool windows, DateTimeOffset start) => windows
        ?
        [
            new("demo", "WORKSTATION", 1, "Active", "Console", start - new TimeSpan(3, 4, 0)),
            new("admin", "WORKSTATION", 3, "Disconnected", "RDP-Tcp#2", start - new TimeSpan(1, 2, 15, 0)),
            new("services", "NT AUTHORITY", 0, "Disconnected", "Services", start - new TimeSpan(3, 4, 12, 0)),
        ]
        :
        [
            new("demo", null, 2, "Active", "seat0", start - new TimeSpan(3, 4, 0)),
            new("demo", null, 5, "Idle", "pts/1", start - new TimeSpan(0, 42, 0)),
            new("admin", null, 7, "Active", "pts/3 (192.168.1.20)", start - new TimeSpan(0, 8, 0)),
        ];

    /// <summary>
    /// Incidents recorded before the demo started, newest first: a hung window, a user mark, an alert, and one from
    /// yesterday (older than the graphs reach).
    /// </summary>
    public static List<Incident> Incidents(DateTimeOffset start, IProcessHistory processes, bool windows)
    {
        const string NoTracing = "Stack and wait analysis needs tracing, which is not available in this version.";
        const string NotElevated = "Not elevated: other users' processes have no details.";
        var hang = start - new TimeSpan(0, 26, 10);
        var marked = start - new TimeSpan(3, 12, 40);
        var alert = start - new TimeSpan(7, 48, 5);
        var yesterday = start - new TimeSpan(1, 2, 30, 0);
        return
        [
            new Incident(Id(1), hang, IncidentKind.Hang, TimeSpan.FromMilliseconds(1430),
                windows ? "Explorer (\"Downloads\") did not respond for 1.4 s." : "Dolphin (\"Downloads\") did not respond for 1.4 s.",
                [
                    "Disk 1 active time rose to 100 % (normal 4 %).",
                    "Disk 1 read rose to 182.4 MiB/s (normal 3.1 MiB/s).",
                    "Memory hard faults rose to 2 140 /s (normal 35 /s).",
                    "The window belongs to process 5302; hung windows are checked every 250 ms.",
                ],
                [NoTracing, NotElevated], processes.GetTop(hang, 5)),
            new Incident(Id(2), marked, IncidentKind.UserMarked, TimeSpan.Zero,
                "You marked this moment as slow; CPU utilization rose to 96.2 % (normal 31.0 %).",
                [
                    "CPU utilization rose to 96.2 % (normal 31.0 %).",
                    "CPU package temperature rose to 88.0 °C (normal 61.5 °C).",
                    "Network receive rose to 412.0 Mbit/s (normal 2.3 Mbit/s).",
                ],
                [NoTracing], processes.GetTop(marked, 5)),
            new Incident(Id(3), alert, IncidentKind.Alert, TimeSpan.FromSeconds(75),
                "Alert \"GPU hot\" started: GPU temperature was 80.6 °C.",
                ["GPU utilization rose to 99.0 % (normal 12.0 %).", "GPU power rose to 412.0 W (normal 48.0 W)."],
                [NoTracing, "Too little data before this moment to compare every sensor with its normal value."],
                processes.GetTop(alert, 5)),
            new Incident(Id(4), yesterday, IncidentKind.UserMarked, TimeSpan.Zero,
                "You marked this moment as slow; nothing stood out in the sensors.",
                [],
                [NoTracing, "Per-process history has nothing this old, so the busiest applications are not known."],
                []),
        ];
    }

    private static Guid Id(int n) => new(n, 0x4E4C, 0x4D, 0x44, 0x45, 0x4D, 0x4F, 0x00, 0x00, 0x00, 0x00);

    private static ServiceInfo Service(string name, string displayName, string? description, ServiceState state,
        ServiceStartMode startMode, int? pid, string? account, string? path) =>
        new(name, displayName, description, state, startMode, pid, account, path);
}
