using Helm.Core.SystemInfo;
using Helm.Platform.Linux.SystemInfo;

namespace Helm.Platform.Linux.Tests.SystemInfo;

/// <summary>The service list against systemctl output captured from systemd 255 (see Fixtures/systeminfo/systemd).</summary>
public sealed class SystemdServiceListTests
{
    private static IReadOnlyList<ServiceInfo> CapturedServices(out ScriptedRunner runner)
    {
        runner = SystemInfoFixtures.CapturedSystemd();
        return new SystemdServiceList(new Systemctl(runner, "/usr/bin/systemctl")).GetServices();
    }

    private static ServiceInfo Service(IReadOnlyList<ServiceInfo> services, string name) =>
        Assert.Single(services, s => s.Name == name);

    [Fact]
    public void Lists_loaded_and_installed_services_once_each_sorted_without_templates_aliases_or_missing_units()
    {
        var services = CapturedServices(out _);

        Assert.Equal(services.Count, services.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(services.Select(s => s.Name).Order(StringComparer.Ordinal), services.Select(s => s.Name));
        Assert.All(services, s => Assert.EndsWith(".service", s.Name, StringComparison.Ordinal));
        Assert.DoesNotContain(services, s => s.Name.Contains("@.", StringComparison.Ordinal)); // getty@.service
        Assert.DoesNotContain(services, s => s.Name == "autovt@.service" || s.Name.StartsWith("dbus-org.", StringComparison.Ordinal));
        Assert.DoesNotContain(services, s => s.Name == "display-manager.service"); // not-found, inactive
        Assert.DoesNotContain(services, s => s.Name == "syslog.service");

        // Loaded but never installed (list-units only) and installed but not loaded (list-unit-files only).
        Assert.Contains(services, s => s.Name == "modprobe@loop.service");
        Assert.Contains(services, s => s.Name == "helm-disabled.service");

        // 115 units shown, 7 of them not-found and inactive.
        Assert.Equal(108, services.Count);
    }

    [Fact]
    public void Running_service_has_pid_account_command_and_description_with_its_spacing()
    {
        var web = Service(CapturedServices(out _), "helm-web.service");

        Assert.Equal("HELM fixture: web   server  (nobody)", web.DisplayName);
        Assert.Null(web.Description);
        Assert.Equal(ServiceState.Running, web.State);
        Assert.Equal(ServiceStartMode.Automatic, web.StartMode);
        Assert.Equal(141, web.ProcessId);
        Assert.Equal("nobody", web.Account);
        Assert.Equal("/bin/sleep infinity", web.ExecutablePath);
    }

    [Fact]
    public void States_start_modes_and_accounts_follow_systemd()
    {
        var services = CapturedServices(out _);

        var failed = Service(services, "helm-fail.service");
        Assert.Equal(ServiceState.Failed, failed.State);
        Assert.Equal(ServiceStartMode.Manual, failed.StartMode); // static
        Assert.Null(failed.ProcessId);
        Assert.Equal("root", failed.Account); // no User=: the system manager runs it as root

        var masked = Service(services, "helm-masked.service");
        Assert.Equal(ServiceState.Stopped, masked.State);
        Assert.Equal(ServiceStartMode.Disabled, masked.StartMode);
        Assert.Null(masked.ExecutablePath);

        var disabled = Service(services, "helm-disabled.service");
        Assert.Equal(ServiceState.Stopped, disabled.State);
        Assert.Equal(ServiceStartMode.Disabled, disabled.StartMode);
        Assert.Equal("HELM fixture: installed but disabled", disabled.DisplayName);

        var dynamic = Service(services, "helm-dyn.service");
        Assert.Equal(ServiceState.Running, dynamic.State);
        Assert.Equal(147, dynamic.ProcessId);
        Assert.Equal("helm-dyn", dynamic.Account); // the running DynamicUser name

        var oneshot = Service(services, "helm-oneshot.service");
        Assert.Equal(ServiceState.Running, oneshot.State); // active (exited)
        Assert.Null(oneshot.ProcessId);
        Assert.Equal(ServiceStartMode.Automatic, oneshot.StartMode);
        Assert.Equal("Überwachung – HELM fixture oneshot", oneshot.DisplayName);
        Assert.Equal("/bin/sh -c echo a ; echo b", oneshot.ExecutablePath); // first ExecStart, " ; " inside argv

        Assert.Equal(ServiceStartMode.Automatic, Service(services, "console-getty.service").StartMode); // enabled-runtime
        Assert.Equal("@dbus-daemon --system --address=systemd: --nofork --nopidfile --systemd-activation --syslog-only",
            Service(services, "dbus.service").ExecutablePath);
    }

    [Fact]
    public void Escaped_template_instance_keeps_its_name()
    {
        var instance = Service(CapturedServices(out _), @"helm-inst@dev-disk-by\x2duuid-1A2B\x2d3C4D.service");

        Assert.Equal("HELM fixture instance dev/disk/by-uuid/1A2B-3C4D", instance.DisplayName);
        Assert.Equal(ServiceState.Running, instance.State);
        Assert.Equal(153, instance.ProcessId);
    }

    [Fact]
    public void Runs_three_commands_with_options_before_the_separator()
    {
        _ = CapturedServices(out var runner);

        Assert.Equal(3, runner.Calls.Count);
        Assert.All(runner.Calls, c => Assert.Equal("/usr/bin/systemctl", c.Executable));
        Assert.Equal(["--type=service", "--all", "--no-legend", "--plain", "--no-pager", "--", "list-units"],
            runner.Calls[0].Arguments);
        Assert.Equal(["--type=service", "--no-legend", "--no-pager", "--", "list-unit-files"], runner.Calls[1].Arguments);
        var show = runner.Calls[2].Arguments;
        Assert.Equal(["--no-pager", "--property=" + SystemdServiceList.ShowProperties, "--", "show"], show[..4]);
        Assert.Contains(@"helm-inst@dev-disk-by\x2duuid-1A2B\x2d3C4D.service", show);
    }

    [Fact]
    public void Show_is_batched()
    {
        var names = Enumerable.Range(0, 600).Select(i => $"unit{i:000}.service").ToArray();
        var listUnits = string.Join('\n', names.Select(n => $"{n} loaded active running Unit {n}"));
        var batches = new List<int>();
        var runner = new ScriptedRunner()
            .OnOutput(["list-units"], listUnits)
            .OnOutput(["list-unit-files"], string.Empty)
            .On(["show"], arguments =>
            {
                var units = arguments.SkipWhile(a => a != "show").Skip(1).ToList();
                batches.Add(units.Count);
                return new CommandResult(0, string.Join("\n\n", units.Select(u =>
                    $"MainPID=7\nId={u}\nActiveState=active\nUnitFileState=enabled")), string.Empty);
            });

        var services = new SystemdServiceList(new Systemctl(runner, "systemctl")).GetServices();

        Assert.Equal([256, 256, 88], batches);
        Assert.Equal(600, services.Count);
        Assert.All(services, s => Assert.Equal(7, s.ProcessId));
    }

    [Fact]
    public void Failing_show_falls_back_to_the_list_output()
    {
        var runner = new ScriptedRunner()
            .OnOutput(["list-units"], SystemInfoFixtures.Text("systemd", "list-units.txt"))
            .OnOutput(["list-unit-files"], SystemInfoFixtures.Text("systemd", "list-unit-files.txt"))
            .On(["show"], new CommandResult(1, string.Empty, "Failed to connect to bus"));

        var services = new SystemdServiceList(new Systemctl(runner, "systemctl")).GetServices();

        var web = Assert.Single(services, s => s.Name == "helm-web.service");
        Assert.Equal("HELM fixture: web   server  (nobody)", web.DisplayName);
        Assert.Equal(ServiceState.Running, web.State);
        Assert.Equal(ServiceStartMode.Automatic, web.StartMode);
        Assert.Null(web.ProcessId);
        Assert.Null(web.Account);
        Assert.Null(web.ExecutablePath);
        var disabled = Assert.Single(services, s => s.Name == "helm-disabled.service");
        Assert.Equal(ServiceState.Stopped, disabled.State);
        Assert.Equal(ServiceStartMode.Disabled, disabled.StartMode);
        Assert.Equal("helm-disabled.service", disabled.DisplayName);
        Assert.DoesNotContain(services, s => s.Name == "display-manager.service");
    }

    [Fact]
    public void Failing_list_units_throws_with_systemctls_message()
    {
        var runner = new ScriptedRunner().On(["list-units"],
            new CommandResult(1, string.Empty, "System has not been booted with systemd as init system (PID 1).\n"));

        var error = Assert.Throws<IOException>(() =>
            new SystemdServiceList(new Systemctl(runner, "systemctl")).GetServices());

        Assert.Equal("systemctl list-units failed: System has not been booted with systemd as init system (PID 1).",
            error.Message);
    }
}
