using System.Runtime.Versioning;
using Helm.Core.Platform;

namespace Helm.Platform.Linux;

/// <summary>Linux backend: reads procfs and sysfs. Works unprivileged; root only adds detail.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxPlatform(LinuxPlatformOptions? options = null) : IPlatformBackend
{
    private readonly LinuxPlatformOptions _options = options ?? new LinuxPlatformOptions();

    public string Name => "linux";

    public void Configure(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        LinuxSources.Register(builder, _options);
        LinuxProviders.Register(builder, _options);

        // System lists (services, startup items, users): read below RunRoot, EtcRoot and HomeDirectory.
        SystemInfo.LinuxSystemInfo.Register(builder, _options);

        // Per-process GPU and network use, connections and the firewall.
        LinuxActivity.Register(builder, _options);
    }
}

/// <summary>Filesystem roots, replaceable so tests can run against captured fixtures on any OS.</summary>
public sealed class LinuxPlatformOptions
{
    public string ProcRoot { get; init; } = "/proc";
    public string SysRoot { get; init; } = "/sys";

    /// <summary>Root for files such as <c>/etc/os-release</c>.</summary>
    public string EtcRoot { get; init; } = "/etc";

    /// <summary>Root for vendor files such as <c>/usr/lib/os-release</c> (read when <c>/etc</c> has none).</summary>
    public string UsrLibRoot { get; init; } = "/usr/lib";

    /// <summary>
    /// Root of runtime state: <c>/run/systemd/system</c> (is systemd running) and <c>/run/utmp</c> (logins). Only the
    /// live <c>/run</c> also falls back to the legacy <c>/var/run/utmp</c>, and only it lets the service list use
    /// systemctl, which always describes the running machine.
    /// </summary>
    public string RunRoot { get; init; } = LiveRunRoot;

    /// <summary>
    /// Home directory whose <c>~/.config/autostart</c> is listed. Null means this process's user: <c>$HOME</c>, and
    /// <c>$XDG_CONFIG_HOME</c> when set. An explicit directory always uses its own <c>.config/autostart</c>.
    /// </summary>
    public string? HomeDirectory { get; init; }

    internal const string LiveRunRoot = "/run";
}
