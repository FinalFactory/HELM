using Helm.Core.SystemInfo;
using Helm.Platform.Linux.SystemInfo;
using Helm.Platform.Linux.Tests.Sources;

namespace Helm.Platform.Linux.Tests.SystemInfo;

/// <summary>XDG autostart and systemd user units (Fixtures/systeminfo/autostart).</summary>
public sealed class LinuxStartupItemsTests
{
    private static LinuxSystemInfoOptions FixtureOptions(ICommandRunner? runner = null) => new()
    {
        EtcRoot = SystemInfoFixtures.PathOf("autostart", "etc"),
        ConfigHome = SystemInfoFixtures.PathOf("autostart", "config"),
        HomeDirectory = SystemInfoFixtures.PathOf("autostart", "home"),
        Commands = runner ?? new ScriptedRunner(),
    };

    private static IReadOnlyList<StartupItem> FixtureItems() =>
        new LinuxStartupItems(FixtureOptions(), userSystemctl: null).GetStartupItems();

    [Fact]
    public void Machine_and_user_entries_are_listed_and_user_files_override_machine_files_by_name()
    {
        var items = FixtureItems();

        // $XDG_CONFIG_HOME is the fixture folder (outside the home directory), so it is shown as it is.
        var user = SystemInfoFixtures.PathOf("autostart", "config") + "/autostart";
        Assert.Equal(
        [
            ("Evolution Alarm Notify", user, StartupScope.User),
            ("My App Nightly", user, StartupScope.User),
            ("no-name", user, StartupScope.User),
            ("Print Queue Applet", "/etc/xdg/autostart", StartupScope.Machine),
            ("Snap user application autostart helper", user, StartupScope.User),
            ("User folders update", "/etc/xdg/autostart", StartupScope.Machine),
        ], items.Select(i => (i.Name, i.Location, i.Scope)));
    }

    [Fact]
    public void Hidden_and_gnome_disabled_entries_are_disabled_and_only_show_in_is_ignored()
    {
        var items = FixtureItems().ToDictionary(i => i.Name);

        // User file with only Hidden=true: name and command come from the machine file it overrides.
        var evolution = items["Evolution Alarm Notify"];
        Assert.False(evolution.Enabled);
        Assert.Equal("/usr/libexec/evolution-data-server/evolution-alarm-notify", evolution.Command);
        Assert.Equal(StartupScope.User, evolution.Scope);

        Assert.False(items["Print Queue Applet"].Enabled); // X-GNOME-Autostart-enabled=false, NotShowIn=GNOME
        Assert.False(items["no-name"].Enabled); // X-GNOME-Autostart-enabled=False
        Assert.True(items["User folders update"].Enabled);

        // The user copy replaces the machine file completely (its own Exec).
        var snap = items["Snap user application autostart helper"];
        Assert.False(snap.Enabled);
        Assert.Equal("/usr/bin/snap userd --autostart --user-copy", snap.Command);
        Assert.Equal(StartupScope.User, snap.Scope);
    }

    [Fact]
    public void Values_are_unescaped_and_other_groups_and_localized_keys_are_ignored()
    {
        var app = Assert.Single(FixtureItems(), i => i.Name == "My App Nightly");

        Assert.True(app.Enabled); // Hidden=true only in [Desktop Action NewWindow]
        Assert.Equal(@"/opt/my\app/bin/my-app --minimized %U", app.Command);
    }

    [Theory]
    [InlineData(null, "~/.config/autostart")]
    [InlineData("/home/a/.cfg", "~/.cfg/autostart")]
    [InlineData("/srv/config", "/srv/config/autostart")]
    public void User_location_is_shown_relative_to_home(string? configHome, string expected) =>
        Assert.Equal(expected,
            new LinuxSystemInfoOptions { HomeDirectory = "/home/a/", ConfigHome = configHome }.UserAutostartLocation);

    [Fact]
    public void Default_user_directory_is_dot_config_autostart_in_the_home_directory()
    {
        using var tree = FixtureTree.Empty();
        tree.Write("home/alice/.config/autostart/a.desktop", "[Desktop Entry]\nName=A\nExec=a\n");
        var options = new LinuxSystemInfoOptions
        {
            EtcRoot = tree.PathOf("etc"),
            HomeDirectory = tree.PathOf("home/alice"),
        };

        var item = Assert.Single(new LinuxStartupItems(options, null).GetStartupItems());

        Assert.Equal(new StartupItem("A", "a", "~/.config/autostart", StartupScope.User, true), item);
    }

    [Fact]
    public void Missing_directories_and_no_home_give_an_empty_list()
    {
        using var tree = FixtureTree.Empty();
        var options = new LinuxSystemInfoOptions { EtcRoot = tree.PathOf("nothing") };

        Assert.Empty(new LinuxStartupItems(options, null).GetStartupItems());
    }

    [Fact]
    public void Enabled_systemd_user_units_are_added_with_their_command_and_scope()
    {
        using var tree = FixtureTree.Empty();
        tree.Write("home/bob/.config/systemd/user/default.target.wants/syncthing.service", "link");
        var runner = new ScriptedRunner()
            .OnOutput(["--user", "list-unit-files"], """
                pipewire.socket          enabled enabled
                syncthing.service        enabled enabled
                pipewire-pulse.service   enabled enabled
                foo@.service             enabled enabled
                """)
            .OnOutput(["--user", "show"], "Id=syncthing.service\n" +
                "ExecStart={ path=/usr/bin/syncthing ; argv[]=/usr/bin/syncthing serve --no-browser ; ignore_errors=no }\n\n" +
                "Id=pipewire-pulse.service\nExecStart={ path=/usr/bin/pipewire-pulse ; argv[]=/usr/bin/pipewire-pulse ; ignore_errors=no }\n\n" +
                "Id=pipewire.socket\n");
        var options = new LinuxSystemInfoOptions
        {
            EtcRoot = tree.PathOf("etc"),
            HomeDirectory = tree.PathOf("home/bob"),
            Commands = runner,
        };

        var items = new LinuxStartupItems(options, new Systemctl(runner, "/usr/bin/systemctl", user: true))
            .GetStartupItems();

        Assert.Equal(
        [
            new StartupItem("pipewire-pulse.service", "/usr/bin/pipewire-pulse", "/etc/systemd/user",
                StartupScope.Machine, true),
            new StartupItem("pipewire.socket", "pipewire.socket", "/etc/systemd/user", StartupScope.Machine, true),
            new StartupItem("syncthing.service", "/usr/bin/syncthing serve --no-browser", "~/.config/systemd/user",
                StartupScope.User, true),
        ], items);
        Assert.Equal(["--user", "--state=enabled", "--no-legend", "--no-pager", "--", "list-unit-files"],
            runner.Calls[0].Arguments);
    }

    [Fact]
    public void Failing_user_manager_only_drops_the_units()
    {
        var runner = new ScriptedRunner().On(["--user", "list-unit-files"],
            new CommandResult(1, string.Empty, "Failed to connect to bus: No medium found"));

        var items = new LinuxStartupItems(FixtureOptions(runner), new Systemctl(runner, "systemctl", user: true))
            .GetStartupItems();

        Assert.Equal(6, items.Count);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public void Desktop_entry_parsing_handles_booleans_comments_and_missing_keys()
    {
        var entry = DesktopEntry.Parse("# c\n[Other]\nName=Wrong\n[Desktop Entry]\n Name = Spaced \nHidden=1\nHidden=false\n");

        Assert.Equal("Spaced", entry.Name);
        Assert.Null(entry.Exec);
        Assert.True(entry.Hidden); // the first value counts
        Assert.False(entry.Enabled);
        Assert.True(DesktopEntry.Parse("[Desktop Entry]\nHidden=maybe\n").Enabled);
        Assert.Equal("a\tb\\c\\qd", DesktopEntry.Parse("[Desktop Entry]\nExec=a\\tb\\\\c\\qd\n").Exec);
    }
}
