using Helm.Collector;
using Helm.Runtime.Settings;

namespace Helm.Ipc.Tests;

/// <summary>The collector's command line, log and launch helpers.</summary>
public sealed class CollectorProgramTests
{
    [Fact]
    public void Defaults_are_a_user_collector_in_the_foreground()
    {
        var options = CollectorOptions.Parse([], out var error);
        Assert.Null(error);
        Assert.Null(options.RunMode);
        Assert.Equal("foreground", options.Role);
        Assert.False(options.SystemWide);
        Assert.Equal(CollectorPaths.UserSocket, options.EffectiveSocketPath);
        Assert.Null(options.EffectiveSettingsPath);
    }

    [Fact]
    public void Run_modes_choose_role_paths_and_scope()
    {
        var child = CollectorOptions.Parse(["--run-mode", "with-ui", "--parent-pid", "4120", "--foreground"], out var error);
        Assert.Null(error);
        Assert.Equal((RunMode.WithUi, "child", 4120, true), (child.RunMode!.Value, child.Role, child.ParentProcessId!.Value, child.Foreground));

        Assert.Equal("session", CollectorOptions.Parse(["--run-mode", "with_session"], out _).Role);

        var service = CollectorOptions.Parse(["--run-mode", "always-on"], out error);
        Assert.Null(error);
        Assert.True(service.SystemWide);
        Assert.Equal("service", service.Role);
        Assert.Equal(CollectorPaths.SystemSocket, service.EffectiveSocketPath);
        Assert.Equal(CollectorPaths.SystemSettingsFile, service.EffectiveSettingsPath);
        Assert.False(service.AcceptChanges);

        var socket = Path.Combine(Path.GetTempPath(), "x.sock");
        var custom = CollectorOptions.Parse(["--socket", socket, "--accept-changes", "--service"], out error);
        Assert.Null(error);
        Assert.Equal(socket, custom.EffectiveSocketPath);
        Assert.True(custom.AcceptChanges);
        Assert.Equal("service", custom.Role);
    }

    [Fact]
    public void Restart_mode_follows_the_role_and_the_supervisor()
    {
        CollectorOptions Parse(params string[] args)
        {
            var options = CollectorOptions.Parse(args, out var error);
            Assert.Null(error);
            Assert.Equal(args, options.Arguments);
            return options;
        }

        // Started by the app or at login without a supervisor: the collector starts its successor itself.
        Assert.Equal(RestartMode.Relaunch, CollectorRestart.ModeFor(Parse("--run-mode", "with-ui", "--parent-pid", "5"), null));
        Assert.Equal(RestartMode.Relaunch, CollectorRestart.ModeFor(Parse("--run-mode", "with-session"), null));
        // Under systemd or launchd: exit with the restart code and let it start the collector again.
        Assert.Equal(RestartMode.Supervisor, CollectorRestart.ModeFor(Parse("--run-mode", "with-session"), "systemd"));
        Assert.Equal(RestartMode.Supervisor, CollectorRestart.ModeFor(Parse("--run-mode", "always-on"), "launchd"));
        // By hand, or the Windows service (recovery actions only follow failures): not offered.
        Assert.Equal(RestartMode.None, CollectorRestart.ModeFor(Parse(), null));
        Assert.Equal(RestartMode.None, CollectorRestart.ModeFor(Parse("--run-mode", "always-on"), null));
        Assert.Equal(RestartMode.None, CollectorRestart.ModeFor(Parse("--run-mode", "always-on", "--service"), null));
        Assert.Equal(3, CollectorExitCodes.Restart);
    }

    [Fact]
    public void This_test_process_is_not_taken_for_a_supervised_collector()
    {
        // Test runners are not systemd or launchd jobs (and the variables are checked together with the parent).
        Assert.Null(CollectorRestart.DetectSupervisor());
    }

    [Theory]
    [InlineData("--run-mode", "sometimes")]
    [InlineData("--run-mode")]
    [InlineData("--parent-pid", "-3")]
    [InlineData("--socket")]
    [InlineData("--bogus")]
    public void Bad_arguments_are_reported(params string[] args)
    {
        CollectorOptions.Parse(args, out var error);
        Assert.NotNull(error);
    }

    [Fact]
    public void Run_mode_arguments_round_trip()
    {
        foreach (var mode in Enum.GetValues<RunMode>())
        {
            Assert.True(CollectorLaunch.TryParseRunMode(CollectorLaunch.ToArgument(mode), out var parsed));
            Assert.Equal(mode, parsed);
        }

        Assert.False(CollectorLaunch.TryParseRunMode("never", out _));
        Assert.False(CollectorLaunch.TryParseRunMode(null, out _));
    }

    [Fact]
    public void Log_rolls_over_at_its_size_limit()
    {
        using var dir = new TempDirectory();
        var path = dir.File("collector.log");
        using (var log = new RollingLog(path, echo: null))
        {
            var line = new string('x', 1000);
            for (var i = 0; i < 700; i++)
            {
                log.Write(line);
            }
        }

        Assert.True(new FileInfo(path).Length <= RollingLog.MaxBytes);
        Assert.True(File.Exists(path + ".1"));
        Assert.True(new FileInfo(path + ".1").Length <= RollingLog.MaxBytes);
    }
}
