namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Where the system lists look. The backend derives it from <see cref="LinuxPlatformOptions"/>
/// (<see cref="ForPlatform"/>); tests also build it directly to script the systemctl calls with an
/// <see cref="ICommandRunner"/>.
/// </summary>
internal sealed class LinuxSystemInfoOptions
{
    public string ProcRoot { get; init; } = "/proc";

    /// <summary>Root of <c>/etc/xdg/autostart</c>.</summary>
    public string EtcRoot { get; init; } = "/etc";

    /// <summary>Root of <c>/run/systemd/system</c> and <c>/run/utmp</c>.</summary>
    public string RunRoot { get; init; } = "/run";

    /// <summary>The legacy <c>/var/run</c> (a symlink to <c>/run</c> on current systems), read when /run has no utmp.</summary>
    public string VarRunRoot { get; init; } = "/var/run";

    /// <summary>Home directory of the user whose autostart entries are listed, or null when unknown.</summary>
    public string? HomeDirectory { get; init; }

    /// <summary><c>$XDG_CONFIG_HOME</c>; null means <c>~/.config</c>.</summary>
    public string? ConfigHome { get; init; }

    public ICommandRunner Commands { get; init; } = ProcessCommandRunner.Instance;

    /// <summary>Overrides the systemctl lookup in <see cref="Systemctl.KnownPaths"/> (tests).</summary>
    public string? SystemctlPath { get; init; }

    /// <summary>
    /// False when <see cref="RunRoot"/> is a captured tree: systemctl always talks to the running machine's systemd,
    /// so services (and systemd user units in the startup items) would mix live data into the tree's lists.
    /// </summary>
    public bool UseSystemctl { get; init; } = true;

    /// <summary>The CPU architecture whose <c>struct utmp</c> layout applies.</summary>
    public System.Runtime.InteropServices.Architecture Architecture { get; init; } =
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;

    /// <summary><c>$XDG_CONFIG_HOME/autostart</c> or <c>~/.config/autostart</c>; null without a home directory.</summary>
    public string? UserAutostartDirectory =>
        ConfigHome is not null ? Path.Combine(ConfigHome, "autostart")
        : HomeDirectory is not null ? Path.Combine(HomeDirectory, ".config", "autostart")
        : null;

    /// <summary>How <see cref="UserAutostartDirectory"/> is shown: <c>~/.config/autostart</c>.</summary>
    public string UserAutostartLocation =>
        ConfigHome is null ? "~/.config/autostart" : HomeRelative(ConfigHome) + "/autostart";

    public string MachineAutostartDirectory => Path.Combine(EtcRoot, "xdg", "autostart");

    /// <summary>How <see cref="MachineAutostartDirectory"/> is shown (the real path, also for fixture roots).</summary>
    public const string MachineAutostartLocation = "/etc/xdg/autostart";

    /// <summary><paramref name="path"/> with the home directory written as <c>~</c>.</summary>
    public string HomeRelative(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (HomeDirectory is { Length: > 0 } home)
        {
            var trimmed = home.TrimEnd('/');
            if (path == trimmed)
            {
                return "~";
            }

            if (path.StartsWith(trimmed + "/", StringComparison.Ordinal))
            {
                return "~" + path[trimmed.Length..];
            }
        }

        return path;
    }

    /// <summary>
    /// The lists for a backend's roots. Live defaults: <c>/run</c> with the legacy <c>/var/run</c> fallback,
    /// systemctl, and this process's <c>$HOME</c> and <c>$XDG_CONFIG_HOME</c>. Other roots (captured trees) read only
    /// below themselves: no <c>/var/run</c> fallback, no systemctl, no environment.
    /// </summary>
    public static LinuxSystemInfoOptions ForPlatform(LinuxPlatformOptions platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var liveRun = platform.RunRoot == LinuxPlatformOptions.LiveRunRoot;
        string? home = platform.HomeDirectory;
        string? configHome = null;
        if (home is null)
        {
            home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home))
            {
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            // The spec says a relative XDG_CONFIG_HOME is invalid and must be ignored.
            configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(configHome) || !Path.IsPathRooted(configHome))
            {
                configHome = null;
            }
        }

        return new LinuxSystemInfoOptions
        {
            ProcRoot = platform.ProcRoot,
            EtcRoot = platform.EtcRoot,
            RunRoot = platform.RunRoot,
            VarRunRoot = liveRun ? "/var/run" : platform.RunRoot,
            HomeDirectory = string.IsNullOrEmpty(home) ? null : home,
            ConfigHome = configHome,
            UseSystemctl = liveRun,
        };
    }
}
