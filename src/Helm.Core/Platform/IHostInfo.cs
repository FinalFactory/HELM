namespace Helm.Core.Platform;

/// <summary>Static facts about the machine and OS, for the title bar and the Hardware view. Thread-safe.</summary>
public interface IHostInfo
{
    string HostName { get; }

    /// <summary>OS product name, for example "Windows 11 Pro", "Ubuntu 24.04.1 LTS", "macOS 15.1".</summary>
    string OsName { get; }

    /// <summary>OS or kernel version string.</summary>
    string OsVersion { get; }

    /// <summary>Boot time, or null when unknown. Uptime is derived from it.</summary>
    DateTimeOffset? BootTime { get; }
}
