using System.Runtime.InteropServices;
using Helm.Core.Platform;
using Helm.Core.SystemInfo;
using Helm.Platform.Linux.SystemInfo;
using Helm.Platform.Linux.Tests.Sources;

namespace Helm.Platform.Linux.Tests.SystemInfo;

public sealed class LinuxSystemInfoRegistrationTests
{
    [Fact]
    public void Systemd_machine_registers_every_list_and_control_without_spawning_anything()
    {
        using var tree = FixtureTree.Empty();
        tree.CreateDirectory("run/systemd/system");
        tree.Write("run/utmp", string.Empty);
        var runner = new ScriptedRunner();

        using var services = Build(Options(tree, runner));

        Assert.True(services.Has<IServiceList>());
        Assert.True(services.Has<IServiceControl>());
        Assert.True(services.Has<IStartupItems>());
        Assert.True(services.Has<IUserSessions>());
        Assert.Equal([LinuxSystemInfo.HangDetectionDiagnostic], services.Diagnostics);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Without_systemd_services_are_not_registered_and_the_diagnostic_says_why()
    {
        using var tree = FixtureTree.Empty();

        using var services = Build(Options(tree, new ScriptedRunner()));

        Assert.False(services.Has<IServiceList>());
        Assert.False(services.Has<IServiceControl>());
        Assert.True(services.Has<IStartupItems>());
        Assert.True(services.Has<IUserSessions>());
        Assert.Contains(services.Diagnostics, d =>
            d.StartsWith("Services not available: systemd is not running (no /run/systemd/system", StringComparison.Ordinal));
        Assert.Contains(services.Diagnostics, d => d.StartsWith("Users: no /run/utmp", StringComparison.Ordinal));
        Assert.Contains(LinuxSystemInfo.HangDetectionDiagnostic, services.Diagnostics);
        Assert.Empty(services.Get<IUserSessions>()!.GetSessions());
    }

    [Fact]
    public void Missing_systemctl_and_unknown_utmp_layout_are_explained()
    {
        using var tree = FixtureTree.Empty();
        tree.CreateDirectory("run/systemd/system");
        var options = new LinuxSystemInfoOptions
        {
            ProcRoot = tree.PathOf("proc"),
            EtcRoot = tree.PathOf("etc"),
            RunRoot = tree.PathOf("run"),
            VarRunRoot = tree.PathOf("var/run"),
            Commands = new ScriptedRunner(),
            SystemctlPath = null,
            Architecture = Architecture.RiscV64,
        };

        using var services = Build(options);

        // On a developer machine without systemctl in the known paths the lookup fails; with it, it succeeds.
        if (Systemctl.Find(File.Exists) is null)
        {
            Assert.False(services.Has<IServiceList>());
            Assert.Contains(services.Diagnostics, d => d.Contains("systemctl was not found", StringComparison.Ordinal));
        }

        Assert.False(services.Has<IUserSessions>());
        Assert.Contains(services.Diagnostics, d =>
            d == "Users not available: the utmp record layout of RiscV64 is not known (supported: x64, arm64).");
    }

    [Fact]
    public void Fixture_platform_options_read_the_lists_from_the_tree_and_never_from_the_machine()
    {
        using var tree = FixtureTree.Empty();
        tree.CreateDirectory("run/systemd/system").CreateDirectory("proc/1001");
        var utmp = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "utmp-arm64.bin" : "utmp-x64.bin";
        File.Copy(SystemInfoFixtures.PathOf("utmp", utmp), tree.PathOf("run/utmp"));
        tree.Write("home/.config/autostart/tool.desktop", "[Desktop Entry]\nName=Tool\nExec=/opt/tool\n");
        tree.Write("etc/xdg/autostart/applet.desktop", "[Desktop Entry]\nName=Applet\nExec=/usr/bin/applet\n");

        using var services = PlatformBuilder.Build(new SystemInfoOnlyBackend(tree.Options));

        // systemctl would answer for the running machine, not for the tree.
        Assert.False(services.Has<IServiceList>());
        Assert.False(services.Has<IServiceControl>());
        Assert.Contains(services.Diagnostics, d => d.StartsWith("Services not available: the run directory " +
            tree.PathOf("run") + " is not the live /run", StringComparison.Ordinal));
        Assert.Equal(
        [
            new StartupItem("Applet", "/usr/bin/applet", "/etc/xdg/autostart", StartupScope.Machine, true),
            new StartupItem("Tool", "/opt/tool", "~/.config/autostart", StartupScope.User, true),
        ], services.Get<IStartupItems>()!.GetStartupItems().OrderBy(i => i.Name));
        // Only pid 1001 of the capture exists in the tree.
        Assert.Equal("alice", Assert.Single(services.Get<IUserSessions>()!.GetSessions()).UserName);
    }

    [Fact]
    public void Default_platform_options_give_the_live_locations()
    {
        var options = LinuxSystemInfoOptions.ForPlatform(new LinuxPlatformOptions());

        Assert.Equal("/proc", options.ProcRoot);
        Assert.Equal("/etc", options.EtcRoot);
        Assert.Equal("/run", options.RunRoot);
        Assert.Equal("/var/run", options.VarRunRoot);
        Assert.True(options.UseSystemctl);
        Assert.Null(options.SystemctlPath);
        Assert.Same(ProcessCommandRunner.Instance, options.Commands);
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        Assert.Equal(string.IsNullOrEmpty(home) ? null : home, options.HomeDirectory);
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Assert.Equal(string.IsNullOrEmpty(configHome) || !Path.IsPathRooted(configHome) ? null : configHome,
            options.ConfigHome);
    }

    [Fact]
    public void Explicit_home_directory_uses_its_own_config_folder()
    {
        var options = LinuxSystemInfoOptions.ForPlatform(new LinuxPlatformOptions { HomeDirectory = "/home/test" });

        // $XDG_CONFIG_HOME belongs to this process's user, not to the given home.
        Assert.Null(options.ConfigHome);
        Assert.Equal(Path.Combine("/home/test", ".config", "autostart"), options.UserAutostartDirectory);
        Assert.Equal("/var/run", options.VarRunRoot);
        Assert.True(options.UseSystemctl);
    }

    private static LinuxSystemInfoOptions Options(FixtureTree tree, ICommandRunner runner) => new()
    {
        ProcRoot = tree.PathOf("proc"),
        EtcRoot = tree.PathOf("etc"),
        RunRoot = tree.PathOf("run"),
        VarRunRoot = tree.PathOf("var/run"),
        HomeDirectory = tree.PathOf("home"),
        Commands = runner,
        SystemctlPath = "/usr/bin/systemctl",
        Architecture = Architecture.X64,
    };

    private static PlatformServices Build(LinuxSystemInfoOptions options) =>
        PlatformBuilder.Build(new DelegateBackend(builder => LinuxSystemInfo.Register(builder, options)));

    private sealed class DelegateBackend(Action<PlatformBuilder> configure) : IPlatformBackend
    {
        public string Name => "linux-systeminfo-test";

        public void Configure(PlatformBuilder builder) => configure(builder);
    }

    private sealed class SystemInfoOnlyBackend(LinuxPlatformOptions options) : IPlatformBackend
    {
        public string Name => "linux-systeminfo-fixture";

        public void Configure(PlatformBuilder builder) => LinuxSystemInfo.Register(builder, options);
    }
}
