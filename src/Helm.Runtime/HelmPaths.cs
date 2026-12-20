namespace Helm.Runtime;

/// <summary>
/// Where HELM keeps its files, following each platform's convention. The one place that knows these locations.
/// </summary>
public static class HelmPaths
{
    /// <summary>
    /// User configuration: Windows <c>%APPDATA%\HELM</c>, Linux <c>$XDG_CONFIG_HOME/helm</c> (fallback
    /// <c>~/.config/helm</c>), macOS <c>~/Library/Application Support/HELM</c>.
    /// </summary>
    public static string ConfigDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HELM");
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacApplicationSupport();
            }

            return Path.Combine(XdgDirectory("XDG_CONFIG_HOME", ".config"), "helm");
        }
    }

    /// <summary>
    /// Machine-local state such as the history file: Windows <c>%LOCALAPPDATA%\HELM</c>, Linux
    /// <c>$XDG_STATE_HOME/helm</c> (fallback <c>~/.local/state/helm</c>), macOS
    /// <c>~/Library/Application Support/HELM</c>.
    /// </summary>
    public static string StateDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HELM");
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacApplicationSupport();
            }

            return Path.Combine(XdgDirectory("XDG_STATE_HOME", Path.Combine(".local", "state")), "helm");
        }
    }

    /// <summary>Default history file: <c>history.bin</c> in <see cref="StateDirectory"/>.</summary>
    public static string DefaultHistoryPath => Path.Combine(StateDirectory, HistoryFileName);

    /// <summary>File name of the history inside its directory.</summary>
    public const string HistoryFileName = "history.bin";

    /// <summary>File name of the per-process history, next to <see cref="HistoryFileName"/>.</summary>
    public const string ProcessHistoryFileName = "process-history.bin";

    /// <summary>File name of the recorded incidents (stall diagnosis), next to <see cref="HistoryFileName"/>.</summary>
    public const string IncidentsFileName = "incidents.bin";

    /// <summary>
    /// File name of the per-application network traffic, next to <see cref="HistoryFileName"/>; its connection log is
    /// next to it with the extension <c>.connections</c>.
    /// </summary>
    public const string NetworkActivityFileName = Core.Network.NetworkActivityOptions.DefaultFileName;

    /// <summary>
    /// Creates a folder for history, incidents or the log: owner-only on Linux and macOS (0700). HELM's default
    /// <see cref="StateDirectory"/> is made owner-only also when it exists already (earlier versions created it with
    /// the default 0755); a folder the user chose keeps its mode.
    /// </summary>
    public static void CreateStateDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(StateDirectory)), comparison))
        {
            Core.PrivateFiles.EnsurePrivateDirectory(directory);
        }
        else
        {
            Core.PrivateFiles.CreateDirectory(directory);
        }
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string MacApplicationSupport() =>
        Path.Combine(Home, "Library", "Application Support", "HELM");

    // XDG base directory spec: a relative value is invalid and must be ignored.
    private static string XdgDirectory(string variable, string fallbackBelowHome) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value && Path.IsPathFullyQualified(value)
            ? value
            : Path.Combine(Home, fallbackBelowHome);
}
