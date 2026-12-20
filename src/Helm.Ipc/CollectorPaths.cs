using System.Text;
using Helm.Runtime;

namespace Helm.Ipc;

/// <summary>
/// Where the collector listens and keeps its files. User collectors (with the UI, with the session) use per-user
/// locations that only the user can open; the system service ("always on") uses machine-wide locations. See
/// docs/collector.md for the table and the permissions.
/// </summary>
public static class CollectorPaths
{
    public const string SocketFileName = "collector.sock";

    public const string LogFileName = "collector.log";

    /// <summary>
    /// Longest socket path in UTF-8 bytes: <c>sun_path</c> holds 108 bytes on Linux and Windows and 104 on macOS,
    /// including the terminating zero.
    /// </summary>
    public const int MaxSocketPathBytes = 103;

    /// <summary>
    /// Per-user socket: Windows <c>%LOCALAPPDATA%\HELM\collector.sock</c>, Linux
    /// <c>$XDG_RUNTIME_DIR/helm/collector.sock</c> (fallback <c>~/.local/state/helm/collector.sock</c>), macOS
    /// <c>~/Library/Application Support/HELM/collector.sock</c>.
    /// </summary>
    public static string UserSocket
    {
        get
        {
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime &&
                Path.IsPathFullyQualified(runtime))
            {
                return Path.Combine(runtime, "helm", SocketFileName);
            }

            return Path.Combine(HelmPaths.StateDirectory, SocketFileName);
        }
    }

    /// <summary>
    /// Socket of the system service: Windows <c>%ProgramData%\HELM\collector.sock</c>, Linux
    /// <c>/run/helm/collector.sock</c>, macOS <c>/var/run/helm/collector.sock</c>.
    /// </summary>
    public static string SystemSocket
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(SystemStateDirectory, SocketFileName);
            }

            return OperatingSystem.IsMacOS() ? "/var/run/helm/" + SocketFileName : "/run/helm/" + SocketFileName;
        }
    }

    /// <summary>
    /// History and log of the system service: Windows <c>%ProgramData%\HELM</c>, Linux <c>/var/lib/helm</c>, macOS
    /// <c>/Library/Application Support/HELM</c>.
    /// </summary>
    public static string SystemStateDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HELM");
            }

            return OperatingSystem.IsMacOS() ? "/Library/Application Support/HELM" : "/var/lib/helm";
        }
    }

    /// <summary>
    /// Settings of the system service: Windows <c>%ProgramData%\HELM\settings.toml</c>, Linux
    /// <c>/etc/helm/settings.toml</c>, macOS <c>/Library/Application Support/HELM/settings.toml</c>.
    /// </summary>
    public static string SystemSettingsFile => OperatingSystem.IsLinux()
        ? "/etc/helm/settings.toml"
        : Path.Combine(SystemStateDirectory, "settings.toml");

    /// <summary>Whether <paramref name="path"/> fits in a socket address.</summary>
    public static bool IsValidSocketPath(string path, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!Path.IsPathFullyQualified(path))
        {
            problem = $"The socket path must be absolute: {path}";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(path) > MaxSocketPathBytes)
        {
            problem = $"The socket path is longer than {MaxSocketPathBytes} bytes: {path}";
            return false;
        }

        problem = null;
        return true;
    }
}
