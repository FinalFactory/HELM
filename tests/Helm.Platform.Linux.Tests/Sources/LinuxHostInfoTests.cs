using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Tests.Sources;

public sealed class LinuxHostInfoTests
{
    [Fact]
    public void Captured_wsl_container()
    {
        var host = LinuxHostInfo.Create(FixtureTree.Captured("wsl"));

        Assert.Equal("32ed73a6f1cd", host.HostName);
        Assert.Equal("Ubuntu 24.04.4 LTS", host.OsName);
        Assert.Equal("6.18.33.2-microsoft-standard-WSL2", host.OsVersion);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1791610108), host.BootTime);
    }

    [Fact]
    public void Quoted_pretty_name_with_escapes()
    {
        var host = LinuxHostInfo.Create(FixtureTree.Captured("server"));

        Assert.Equal("server01", host.HostName);
        Assert.Equal("Fedora Linux 41 (Workstation \"Edition\")", host.OsName);
        Assert.Equal("6.11.4-301.fc41.x86_64", host.OsVersion);
        Assert.Equal(new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero), host.BootTime);
    }

    [Theory]
    [InlineData("PRETTY_NAME='Alpine Linux v3.20'", "Alpine Linux v3.20")]
    [InlineData("PRETTY_NAME=Gentoo", "Gentoo")]
    [InlineData("NAME=\"Arch Linux\"\nPRETTY_NAME=\"Arch Linux\"\n", "Arch Linux")]
    [InlineData("PRETTY_NAME_EXTRA=\"x\"\nPRETTY_NAME=\"Debian GNU/Linux 12\"", "Debian GNU/Linux 12")]
    [InlineData("NAME=\"Something\"", "Linux")]
    [InlineData("PRETTY_NAME=\"\"", "Linux")]
    public void Os_name_comes_from_pretty_name_or_falls_back_to_linux(string osRelease, string expected)
    {
        using var tree = FixtureTree.Empty().Write("etc/os-release", osRelease);

        Assert.Equal(expected, LinuxHostInfo.Create(tree.Options).OsName);
    }

    [Fact]
    public void Vendor_os_release_is_read_when_etc_has_none()
    {
        // Image-based systems ship only /usr/lib/os-release (os-release(5)).
        using var tree = FixtureTree.Empty().Write("usr/lib/os-release", "PRETTY_NAME=\"Fedora CoreOS 41\"\n");

        Assert.Equal("Fedora CoreOS 41", LinuxHostInfo.Create(tree.Options).OsName);
    }

    [Fact]
    public void Etc_os_release_takes_precedence_even_without_a_pretty_name()
    {
        using var tree = FixtureTree.Empty()
            .Write("etc/os-release", "NAME=\"Local\"\n")
            .Write("usr/lib/os-release", "PRETTY_NAME=\"Vendor\"\n");

        Assert.Equal("Linux", LinuxHostInfo.Create(tree.Options).OsName);
    }

    [Fact]
    public void Missing_files_give_unknown_values_not_invented_ones()
    {
        using var tree = FixtureTree.Empty();

        var host = LinuxHostInfo.Create(tree.Options);

        Assert.Equal("", host.HostName);
        Assert.Equal("Linux", host.OsName);
        Assert.Equal("", host.OsVersion);
        Assert.Null(host.BootTime);
    }
}
