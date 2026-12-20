using System.Text;
using Helm.Core.Platform;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>Host name, distribution, kernel and boot time, read once at creation. Immutable, so thread-safe.</summary>
internal sealed class LinuxHostInfo : IHostInfo
{
    private LinuxHostInfo(string hostName, string osName, string osVersion, DateTimeOffset? bootTime)
    {
        HostName = hostName;
        OsName = osName;
        OsVersion = osVersion;
        BootTime = bootTime;
    }

    public string HostName { get; }

    /// <summary><c>PRETTY_NAME</c> of the os-release file, for example "Ubuntu 24.04.4 LTS"; else "Linux".</summary>
    public string OsName { get; }

    /// <summary>Kernel release, for example "6.18.33.2-microsoft-standard-WSL2"; empty when unknown.</summary>
    public string OsVersion { get; }

    public DateTimeOffset? BootTime { get; }

    public static LinuxHostInfo Create(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var kernel = Path.Combine(options.ProcRoot, "sys", "kernel");
        var hostName = SysFile.ReadAllTextOrNull(Path.Combine(kernel, "hostname")) ?? "";
        var osVersion = SysFile.ReadAllTextOrNull(Path.Combine(kernel, "osrelease")) ?? "";
        var osName = ReadOsReleaseValue(OsReleasePath(options), "PRETTY_NAME") is { Length: > 0 } pretty
            ? pretty
            : "Linux";

        DateTimeOffset? bootTime = null;
        var stat = SysFile.ReadAllTextOrNull(Path.Combine(options.ProcRoot, "stat"));
        if (stat is not null && ProcStat.TryReadBootTime(Encoding.ASCII.GetBytes(stat), out var seconds))
        {
            bootTime = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return new LinuxHostInfo(hostName, osName, osVersion, bootTime);
    }

    /// <summary>
    /// <c>/etc/os-release</c>, or <c>/usr/lib/os-release</c> when the former does not exist (os-release(5); image-based
    /// and immutable systems ship only the vendor file).
    /// </summary>
    internal static string OsReleasePath(LinuxPlatformOptions options)
    {
        var etc = Path.Combine(options.EtcRoot, "os-release");
        return File.Exists(etc) ? etc : Path.Combine(options.UsrLibRoot, "os-release");
    }

    /// <summary>
    /// Reads one <c>KEY=value</c> assignment of an os-release file. Values may be in double or single quotes with
    /// shell-style backslash escapes (os-release(5)).
    /// </summary>
    internal static string? ReadOsReleaseValue(string path, string key)
    {
        var text = SysFile.ReadAllTextOrNull(path);
        if (text is null)
        {
            return null;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0 || !line.AsSpan(0, equals).SequenceEqual(key))
            {
                continue;
            }

            return Unquote(line[(equals + 1)..]);
        }

        return null;
    }

    private static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] is not ('"' or '\'') || value[^1] != value[0])
        {
            return value;
        }

        var inner = value[1..^1];
        if (value[0] == '\'')
        {
            return inner;
        }

        var result = new StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length && inner[i + 1] is '"' or '\\' or '$' or '`')
            {
                i++;
            }

            result.Append(inner[i]);
        }

        return result.ToString();
    }
}
