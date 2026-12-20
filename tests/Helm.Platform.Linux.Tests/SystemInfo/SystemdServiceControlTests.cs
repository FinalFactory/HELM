using Helm.Platform.Linux.SystemInfo;

namespace Helm.Platform.Linux.Tests.SystemInfo;

public sealed class SystemdServiceControlTests
{
    [Theory]
    [InlineData("ssh.service")]
    [InlineData("getty@tty1.service")]
    [InlineData(@"helm-inst@dev-disk-by\x2duuid-1A2B\x2d3C4D.service")]
    [InlineData("systemd-fsck-root.service")]
    [InlineData("user@1000.service")]
    [InlineData("a:b_c.d.service")]
    public void Valid_service_names_pass(string name) => Assert.True(SystemdUnitName.IsValidServiceName(name));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData(".service")]
    [InlineData("ssh")]
    [InlineData("ssh.socket")]
    [InlineData("-.mount")]
    [InlineData("--help.service")]
    [InlineData("-x.service")]
    [InlineData("getty@.service")]
    [InlineData("a@b@c.service")]
    [InlineData("@x.service")]
    [InlineData("foo bar.service")]
    [InlineData("foo\tbar.service")]
    [InlineData("../etc/passwd.service")]
    [InlineData("a/b.service")]
    [InlineData("a;reboot.service")]
    [InlineData("$(reboot).service")]
    [InlineData("`id`.service")]
    [InlineData("a'b.service")]
    [InlineData("a\"b.service")]
    [InlineData("a\nb.service")]
    [InlineData("üml.service")]
    [InlineData("ssh.service\0")]
    public void Invalid_or_dangerous_names_are_rejected(string? name) =>
        Assert.False(SystemdUnitName.IsValidServiceName(name));

    [Fact]
    public void Name_length_is_limited_to_UNIT_NAME_MAX()
    {
        Assert.True(SystemdUnitName.IsValidServiceName(new string('a', 255 - 8) + ".service"));
        Assert.False(SystemdUnitName.IsValidServiceName(new string('a', 256 - 8) + ".service"));
    }

    [Fact]
    public void Start_and_stop_run_systemctl_without_password_prompt_and_with_the_name_after_the_separator()
    {
        var runner = new ScriptedRunner().On(["start"], new CommandResult(0, string.Empty, string.Empty))
            .On(["stop"], new CommandResult(0, string.Empty, string.Empty));
        var control = new SystemdServiceControl(new Systemctl(runner, "/usr/bin/systemctl"));

        Assert.True(control.TryStart("ssh.service", out var startFailure));
        Assert.True(control.TryStop("getty@tty1.service", out var stopFailure));

        Assert.Null(startFailure);
        Assert.Null(stopFailure);
        Assert.Equal(["--no-ask-password", "--no-pager", "--", "start", "ssh.service"], runner.Calls[0].Arguments);
        Assert.Equal(["--no-ask-password", "--no-pager", "--", "stop", "getty@tty1.service"], runner.Calls[1].Arguments);
        Assert.Equal("/usr/bin/systemctl", runner.Calls[0].Executable);
    }

    [Fact]
    public void Denied_start_returns_systemctls_message()
    {
        var runner = new ScriptedRunner().On(["start"], new CommandResult(4, string.Empty,
            "Failed to start ssh.service: Interactive authentication required.\nSee system logs and 'systemctl status ssh.service' for details.\n"));
        var control = new SystemdServiceControl(new Systemctl(runner, "systemctl"));

        Assert.False(control.TryStart("ssh.service", out var failure));

        Assert.Equal("Failed to start ssh.service: Interactive authentication required.\n" +
            "See system logs and 'systemctl status ssh.service' for details.", failure);
    }

    [Fact]
    public void Failure_without_message_names_the_exit_code_and_a_timeout_says_so()
    {
        var runner = new ScriptedRunner().On(["stop"], new CommandResult(5, string.Empty, " \n"))
            .On(["start"], CommandResult.NotRun("systemctl did not finish within 30 s."));
        var control = new SystemdServiceControl(new Systemctl(runner, "systemctl"));

        Assert.False(control.TryStop("x.service", out var stopFailure));
        Assert.False(control.TryStart("x.service", out var startFailure));

        Assert.Equal("systemctl stop exited with code 5.", stopFailure);
        Assert.Equal("systemctl did not finish within 30 s.", startFailure);
    }

    [Fact]
    public void Invalid_name_never_reaches_systemctl()
    {
        var runner = new ScriptedRunner();
        var control = new SystemdServiceControl(new Systemctl(runner, "systemctl"));

        Assert.False(control.TryStop("--force; reboot", out var failure));

        Assert.Empty(runner.Calls);
        Assert.Equal("'--force; reboot' is not a valid systemd service name.", failure);
    }
}
