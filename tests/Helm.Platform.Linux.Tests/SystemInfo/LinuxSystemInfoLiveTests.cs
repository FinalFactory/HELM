using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.SystemInfo;
using Helm.Platform.Linux.SystemInfo;
using Helm.Platform.Linux.Tests.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Linux.Tests.SystemInfo;

/// <summary>
/// The system lists on the machine or container the tests run on. In the usual Docker container there is no systemd
/// (services must not register and the diagnostic must say why) and often no utmp (an empty list); on a systemd
/// machine the real lists are read.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSystemInfoLiveTests(ITestOutputHelper output)
{
    [LinuxFact]
    public void Platform_registers_the_lists_this_machine_supports_and_explains_the_rest()
    {
        using var services = PlatformBuilder.Build(new LinuxPlatform());
        foreach (var diagnostic in services.Diagnostics)
        {
            output.WriteLine("diagnostic: " + diagnostic);
        }

        Assert.Contains(LinuxSystemInfo.HangDetectionDiagnostic, services.Diagnostics);
        Assert.True(services.Has<IStartupItems>());
        if (Directory.Exists("/run/systemd/system"))
        {
            Assert.True(services.Has<IServiceList>());
            Assert.True(services.Has<IServiceControl>());
            var list = services.Get<IServiceList>()!.GetServices();
            output.WriteLine($"{list.Count} services, {list.Count(s => s.State == ServiceState.Running)} running");
            Assert.NotEmpty(list);
            Assert.Contains(list, s => s.State == ServiceState.Running && s.ProcessId > 0);
        }
        else
        {
            Assert.False(services.Has<IServiceList>());
            Assert.False(services.Has<IServiceControl>());
            Assert.Contains(services.Diagnostics, d => d.StartsWith(
                "Services not available: systemd is not running (no /run/systemd/system", StringComparison.Ordinal));
        }

        Assert.True(services.Has<IUserSessions>()); // the test machines are x64 or arm64
        var sessions = services.Get<IUserSessions>()!.GetSessions();
        output.WriteLine($"{sessions.Count} user sessions");
        if (UtmpUserSessions.FindFile(new LinuxSystemInfoOptions()) is null)
        {
            Assert.Empty(sessions);
            Assert.Contains(services.Diagnostics, d => d.StartsWith("Users: no /run/utmp", StringComparison.Ordinal));
        }

        Assert.All(sessions, s => Assert.False(string.IsNullOrEmpty(s.UserName)));
    }

    /// <summary>
    /// Stops and starts the unit named in <c>HELM_TEST_SYSTEMD_UNIT</c> (opt-in: never touches a developer machine's
    /// services unless asked; used in a systemd container with a throw-away unit).
    /// </summary>
    [LinuxFact]
    public void Opt_in_unit_can_be_stopped_and_started()
    {
        var unit = Environment.GetEnvironmentVariable("HELM_TEST_SYSTEMD_UNIT");
        if (string.IsNullOrEmpty(unit))
        {
            output.WriteLine("HELM_TEST_SYSTEMD_UNIT not set: nothing to control.");
            return;
        }

        using var services = PlatformBuilder.Build(new LinuxPlatform());
        var control = services.Get<IServiceControl>()!;
        var list = services.Get<IServiceList>()!;

        var stopped = control.TryStop(unit, out var stopFailure);
        output.WriteLine($"stop: {stopped} {stopFailure}");
        if (Environment.UserName != "root")
        {
            Assert.False(stopped);
            Assert.False(string.IsNullOrWhiteSpace(stopFailure));
            return;
        }

        Assert.True(stopped, stopFailure);
        Assert.Equal(ServiceState.Stopped, list.GetServices().Single(s => s.Name == unit).State);
        Assert.True(control.TryStart(unit, out var startFailure), startFailure);
        var running = list.GetServices().Single(s => s.Name == unit);
        Assert.Equal(ServiceState.Running, running.State);
        Assert.True(running.ProcessId > 0);
        Assert.False(control.TryStart("helm-does-not-exist.service", out var missing));
        output.WriteLine("missing unit: " + missing);
        Assert.Contains("not found", missing, StringComparison.OrdinalIgnoreCase);
    }

    [LinuxFact]
    public void Startup_items_come_from_a_temporary_home()
    {
        using var tree = FixtureTree.Empty();
        tree.Write("home/.config/autostart/helm-test.desktop", "[Desktop Entry]\nName=HELM test\nExec=/bin/true --x\n");
        tree.Write("home/.config/autostart/off.desktop", "[Desktop Entry]\nName=Off\nExec=/bin/false\nHidden=true\n");
        var options = new LinuxSystemInfoOptions { EtcRoot = tree.PathOf("etc"), HomeDirectory = tree.PathOf("home") };

        var items = new LinuxStartupItems(options, null).GetStartupItems();

        Assert.Equal(
        [
            new StartupItem("HELM test", "/bin/true --x", "~/.config/autostart", StartupScope.User, true),
            new StartupItem("Off", "/bin/false", "~/.config/autostart", StartupScope.User, false),
        ], items);
    }

    [LinuxFact]
    public void Runner_passes_arguments_literally_without_a_shell()
    {
        var result = ProcessCommandRunner.Instance.Run("/bin/echo", ["a  b", "$(id)", "; reboot", "`x`"],
            TimeSpan.FromSeconds(10));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("a  b $(id) ; reboot `x`\n", result.Output);
    }

    [LinuxFact]
    public void Runner_reports_exit_codes_stderr_timeouts_and_missing_programs()
    {
        var failed = ProcessCommandRunner.Instance.Run("/bin/ls", ["/definitely/not/here"], TimeSpan.FromSeconds(10));
        Assert.False(failed.Succeeded);
        Assert.Contains("/definitely/not/here", failed.Error, StringComparison.Ordinal);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var slow = ProcessCommandRunner.Instance.Run("/bin/sleep", ["30"], TimeSpan.FromMilliseconds(300));
        Assert.Equal(-1, slow.ExitCode);
        Assert.Contains("did not finish within", slow.Error, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());

        var missing = ProcessCommandRunner.Instance.Run("/no/such/program", [], TimeSpan.FromSeconds(5));
        Assert.Equal(-1, missing.ExitCode);
        Assert.StartsWith("/no/such/program could not be started", missing.Error, StringComparison.Ordinal);
    }
}
