using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS;

/// <summary>Host name, macOS version and boot time from sysctl, read once.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacHostInfo : IHostInfo
{
    public MacHostInfo()
    {
        HostName = Sysctl.GetString("kern.hostname\0"u8) ?? Environment.MachineName;

        // kern.osproductversion ("15.1") exists since macOS 10.13.4; kern.osrelease is the Darwin version ("24.1.0").
        var product = Sysctl.GetString("kern.osproductversion\0"u8);
        OsName = product is null ? "macOS" : "macOS " + product;
        OsVersion = Sysctl.GetString("kern.osrelease\0"u8) ?? string.Empty;
        BootTime = Sysctl.TryGetStruct<Timeval>("kern.boottime\0"u8, out var boot)
            ? HostInfoMath.ToBootTime(boot)
            : null;
    }

    public string HostName { get; }

    public string OsName { get; }

    public string OsVersion { get; }

    public DateTimeOffset? BootTime { get; }
}

/// <summary>Pure conversions for <see cref="MacHostInfo"/>.</summary>
internal static class HostInfoMath
{
    /// <summary><c>kern.boottime</c> as a UTC time, or null for a zero or out-of-range value.</summary>
    public static DateTimeOffset? ToBootTime(in Timeval boot)
    {
        if (boot.Seconds <= 0 || boot.Microseconds is < 0 or >= 1_000_000 ||
            boot.Seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(boot.Seconds).AddTicks(boot.Microseconds * 10L);
    }
}
