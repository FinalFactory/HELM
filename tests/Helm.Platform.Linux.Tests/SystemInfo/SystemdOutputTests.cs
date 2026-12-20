using Helm.Core.SystemInfo;
using Helm.Platform.Linux.SystemInfo;

namespace Helm.Platform.Linux.Tests.SystemInfo;

public sealed class SystemdOutputTests
{
    [Fact]
    public void List_units_drops_status_glyphs_and_keeps_the_whole_description()
    {
        const string text = """
            ● auditd.service              not-found inactive dead    auditd.service
            * nginx.service               loaded    failed   failed  A high performance web server and a reverse proxy server
              ssh.service                 loaded    active   running OpenBSD Secure Shell server
            getty@tty1.service	loaded	active	running	Getty on tty1
            broken-line.service loaded
            """;

        var units = SystemdOutput.ParseListUnits(text.Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.Equal(["auditd.service", "nginx.service", "ssh.service", "getty@tty1.service"], units.Select(u => u.Name));
        Assert.Equal(new SystemdUnitLine("nginx.service", "loaded", "failed", "failed",
            "A high performance web server and a reverse proxy server"), units[1]);
        Assert.Equal("Getty on tty1", units[3].Description);
    }

    [Fact]
    public void List_unit_files_reads_name_and_state_with_and_without_preset_column()
    {
        var files = SystemdOutput.ParseListUnitFiles("ssh.service  enabled  enabled\nold.service masked\n\n");

        Assert.Equal([new SystemdUnitFileLine("ssh.service", "enabled"), new SystemdUnitFileLine("old.service", "masked")],
            files);
    }

    [Fact]
    public void Show_splits_blocks_at_empty_lines_and_values_at_the_first_equals_sign()
    {
        const string text = "MainPID=1\nExecStart={ path=/a ; argv[]=/a x=1 ; ignore_errors=no }\n" +
            "ExecStart={ path=/b ; argv[]=/b ; ignore_errors=no }\nId=a.service\nDescription=\n\n" +
            "Id=b.service\nDescription=B = b\n";

        var blocks = SystemdOutput.ParseShow(text);

        Assert.Equal(2, blocks.Count);
        Assert.Equal("{ path=/a ; argv[]=/a x=1 ; ignore_errors=no }", blocks[0]["ExecStart"]);
        Assert.Equal(string.Empty, blocks[0]["Description"]);
        Assert.Equal("B = b", blocks[1]["Description"]);
    }

    [Theory]
    [InlineData("{ path=/usr/sbin/sshd ; argv[]=/usr/sbin/sshd -D $SSHD_OPTS ; ignore_errors=no ; start_time=[n/a] ; stop_time=[n/a] ; pid=0 ; code=(null) ; status=0/0 }",
        "/usr/sbin/sshd -D $SSHD_OPTS")]
    [InlineData("{ path=/bin/sh ; argv[]=/bin/sh -c echo a ; echo b ; ignore_errors=no ; pid=0 }", "/bin/sh -c echo a ; echo b")]
    [InlineData("{ path=/opt/x ; argv[]= ; ignore_errors=no }", "/opt/x")]
    [InlineData("{ path=/opt/y }", "/opt/y")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExecStart_yields_the_argv_text(string? value, string? expected) =>
        Assert.Equal(expected, SystemdOutput.ParseExecStart(value));

    [Theory]
    [InlineData("active", ServiceState.Running)]
    [InlineData("reloading", ServiceState.Running)]
    [InlineData("refreshing", ServiceState.Running)]
    [InlineData("inactive", ServiceState.Stopped)]
    [InlineData("failed", ServiceState.Failed)]
    [InlineData("activating", ServiceState.Starting)]
    [InlineData("deactivating", ServiceState.Stopping)]
    [InlineData("maintenance", ServiceState.Unknown)]
    [InlineData(null, ServiceState.Unknown)]
    public void Active_states_map(string? state, ServiceState expected) =>
        Assert.Equal(expected, SystemdOutput.ToState(state));

    [Theory]
    [InlineData("enabled", ServiceStartMode.Automatic)]
    [InlineData("enabled-runtime", ServiceStartMode.Automatic)]
    [InlineData("static", ServiceStartMode.Manual)]
    [InlineData("indirect", ServiceStartMode.Manual)]
    [InlineData("generated", ServiceStartMode.Manual)]
    [InlineData("transient", ServiceStartMode.Manual)]
    [InlineData("linked", ServiceStartMode.Manual)]
    [InlineData("disabled", ServiceStartMode.Disabled)]
    [InlineData("masked", ServiceStartMode.Disabled)]
    [InlineData("masked-runtime", ServiceStartMode.Disabled)]
    [InlineData("bad", ServiceStartMode.Unknown)]
    [InlineData("", ServiceStartMode.Unknown)]
    public void Unit_file_states_map(string state, ServiceStartMode expected) =>
        Assert.Equal(expected, SystemdOutput.ToStartMode(state));

    [Theory]
    [InlineData("1234", 1234)]
    [InlineData("0", null)]
    [InlineData("", null)]
    [InlineData("-1", null)]
    [InlineData("[not set]", null)]
    public void Main_pid_is_positive_or_null(string value, int? expected) =>
        Assert.Equal(expected, SystemdOutput.ParsePid(value));
}
