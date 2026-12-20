using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Microsoft.Win32;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>Host name, Windows edition and version, and boot time. Read once; immutable, so thread-safe.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsHostInfo : IHostInfo
{
    // Windows 11 kept the major version 10; build 22000 is its first release.
    private const uint FirstWindows11Build = 22000;

    private WindowsHostInfo(string hostName, string osName, string osVersion, DateTimeOffset? bootTime)
    {
        HostName = hostName;
        OsName = osName;
        OsVersion = osVersion;
        BootTime = bootTime;
    }

    public string HostName { get; }

    public string OsName { get; }

    public string OsVersion { get; }

    public DateTimeOffset? BootTime { get; }

    public static WindowsHostInfo Create()
    {
        var version = new RtlOsVersionInfo { OsVersionInfoSize = (uint)sizeof(RtlOsVersionInfo) };
        var hasVersion = RtlGetVersion(ref version) >= 0;

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var productName = key?.GetValue("ProductName") as string;
        var displayVersion = key?.GetValue("DisplayVersion") as string;
        var ubr = key?.GetValue("UBR") is int revision ? (int?)revision : null;

        var osName = FormatOsName(productName, displayVersion, hasVersion ? version.BuildNumber : 0);
        var osVersion = hasVersion
            ? FormatOsVersion(version.MajorVersion, version.MinorVersion, version.BuildNumber, ubr)
            : Environment.OSVersion.Version.ToString();
        return new WindowsHostInfo(ReadHostName(), osName, osVersion, ReadBootTime());
    }

    /// <summary>
    /// "Windows 11 Pro 25H2". The registry ProductName still says "Windows 10" on Windows 11, so it is corrected by
    /// build number.
    /// </summary>
    internal static string FormatOsName(string? productName, string? displayVersion, uint build)
    {
        var name = string.IsNullOrWhiteSpace(productName) ? "Windows" : productName.Trim();
        if (build >= FirstWindows11Build && name.StartsWith("Windows 10", StringComparison.Ordinal))
        {
            name = string.Concat("Windows 11", name.AsSpan("Windows 10".Length));
        }

        return string.IsNullOrWhiteSpace(displayVersion) ? name : name + " " + displayVersion.Trim();
    }

    /// <summary>"10.0.26200.6899"; the update build revision is left out when unknown.</summary>
    internal static string FormatOsVersion(uint major, uint minor, uint build, int? updateRevision) =>
        updateRevision is { } ubr
            ? string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{build}.{ubr}")
            : string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{build}");

    private static string ReadHostName()
    {
        const int capacity = 256;
        var buffer = stackalloc char[capacity];
        var size = (uint)capacity;
        return GetComputerNameEx(ComputerNameDnsHostname, buffer, ref size) && size > 0
            ? new string(buffer, 0, (int)size)
            : Environment.MachineName;
    }

    private static DateTimeOffset? ReadBootTime()
    {
        SystemTimeOfDayInfo info;
        uint returned = 0;
        if (NtQuerySystemInformation(SysInfoClassTimeOfDay, &info, (uint)sizeof(SystemTimeOfDayInfo), &returned) < 0 ||
            returned < sizeof(long) || info.BootTime <= 0)
        {
            return null;
        }

        return new DateTimeOffset(DateTime.FromFileTimeUtc(info.BootTime), TimeSpan.Zero);
    }
}
