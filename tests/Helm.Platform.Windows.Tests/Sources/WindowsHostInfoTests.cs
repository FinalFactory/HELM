using System.Runtime.Versioning;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsHostInfoTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Host_info_is_plausible()
    {
        var host = WindowsHostInfo.Create();
        output.WriteLine($"{host.HostName} | {host.OsName} | {host.OsVersion} | booted {host.BootTime:u}");

        Assert.Equal(Environment.MachineName, host.HostName, ignoreCase: true);
        Assert.StartsWith("Windows", host.OsName, StringComparison.Ordinal);
        var version = Environment.OSVersion.Version;
        Assert.StartsWith($"{version.Major}.{version.Minor}.{version.Build}.", host.OsVersion,
            StringComparison.Ordinal);
        if (version.Build >= 22000 && !host.OsName.StartsWith("Windows Server", StringComparison.Ordinal))
        {
            Assert.StartsWith("Windows 11", host.OsName, StringComparison.Ordinal);
        }

        // Boot time agrees with the tick count (milliseconds since boot, including sleep).
        Assert.NotNull(host.BootTime);
        var uptimeFromBoot = DateTimeOffset.UtcNow - host.BootTime.Value;
        var uptimeFromTicks = TimeSpan.FromMilliseconds(Environment.TickCount64);
        Assert.InRange((uptimeFromBoot - uptimeFromTicks).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [WindowsFact]
    public void Os_name_is_corrected_for_windows_11()
    {
        Assert.Equal("Windows 11 Pro 25H2", WindowsHostInfo.FormatOsName("Windows 10 Pro", "25H2", 26200));
        Assert.Equal("Windows 10 Pro 22H2", WindowsHostInfo.FormatOsName("Windows 10 Pro", "22H2", 19045));
        Assert.Equal("Windows Server 2025 Datacenter",
            WindowsHostInfo.FormatOsName("Windows Server 2025 Datacenter", null, 26100));
        Assert.Equal("Windows", WindowsHostInfo.FormatOsName(null, " ", 26200));
        Assert.Equal("10.0.26200.6899", WindowsHostInfo.FormatOsVersion(10, 0, 26200, 6899));
        Assert.Equal("10.0.26200", WindowsHostInfo.FormatOsVersion(10, 0, 26200, null));
    }
}
