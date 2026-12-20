using Helm.Core.Network;
using Helm.Platform.MacOS.Firewall;
using Helm.Platform.MacOS.SystemInfo;

namespace Helm.Platform.MacOS.Tests.Firewall;

/// <summary>
/// socketfilterfw output and the commands HELM builds. The outputs are written after Apple's tool as documented and
/// shown in public examples (macOS 13 to 15): no Mac is available to capture them.
/// </summary>
public sealed class MacFirewallTests
{
    private const string ListApps = """
        ALF: total number of apps = 3

        1 :  /Applications/Dropbox.app
        	 ( Allow incoming connections )

        2 :  /usr/local/bin/node
        	 ( Block incoming connections )

        3 :  /Applications/Visual Studio Code.app
                 (Allow incoming connections)
        """;

    [Theory]
    [InlineData("Firewall is enabled. (State = 1)", 1)]
    [InlineData("Firewall is disabled. (State = 0)", 0)]
    [InlineData("Firewall is blocking all non-essential incoming connections. (State = 2)", 2)]
    [InlineData("Firewall is enabled.", 1)]
    public void Global_state_parses(string output, int expected) =>
        Assert.Equal(expected, SocketFilterOutput.ParseGlobalState(output));

    [Fact]
    public void Unknown_global_state_is_null() => Assert.Null(SocketFilterOutput.ParseGlobalState("something else"));

    [Theory]
    [InlineData("Firewall stealth mode is on", true)]
    [InlineData("Firewall stealth mode is off", false)]
    [InlineData("Stealth mode enabled", true)]
    [InlineData("Stealth mode disabled", false)]
    [InlineData("Firewall has block all state set to enabled.", true)]
    [InlineData("Firewall has block all state set to disabled.", false)]
    [InlineData("???", null)]
    public void Switches_parse(string output, bool? expected) =>
        Assert.Equal(expected, SocketFilterOutput.ParseSwitch(output));

    [Fact]
    public void Listapps_gives_paths_and_actions_in_both_spacing_styles()
    {
        var apps = SocketFilterOutput.ParseApps(ListApps);

        Assert.Equal(
            [
                new ApplicationFirewallEntry("/Applications/Dropbox.app", false),
                new ApplicationFirewallEntry("/usr/local/bin/node", true),
                new ApplicationFirewallEntry("/Applications/Visual Studio Code.app", false),
            ], apps);
        Assert.Empty(SocketFilterOutput.ParseApps("ALF: total number of apps = 0 \n"));
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("")]
    [InlineData("/Applications/It's.app")]
    [InlineData("/usr/bin/a\"b")]
    [InlineData("/usr/bin/a\\b")]
    [InlineData("/usr/bin/a\nrm -rf /")]
    [InlineData("/usr/bin/../bin/ls")]
    [InlineData("/usr//bin/ls")]
    [InlineData("/usr/./bin/ls")]
    [InlineData("/usr/bin/missing")]
    [InlineData("/Applications/Missing.app")]
    public void Unsafe_or_missing_paths_are_rejected(string path) =>
        Assert.NotNull(ProgramPathValidator.Validate(path, Exists, IsBundle));

    [Theory]
    [InlineData("/usr/local/bin/node")]
    [InlineData("/Applications/Visual Studio Code.app")]
    [InlineData("/Applications/Visual Studio Code.app/")]
    [InlineData("/Applications/Tom & Jerry (beta) $HOME `x`.app")]
    public void Normal_paths_pass(string path) => Assert.Null(ProgramPathValidator.Validate(path, Exists, IsBundle));

    [Fact]
    public void Unprivileged_block_runs_one_osascript_with_both_steps_quoted()
    {
        var runner = new RecordingRunner();
        var firewall = Create(runner, isRoot: false);

        Assert.True(firewall.TryBlockProgram("/Applications/Tom & Jerry (beta) $HOME `x`.app/Contents/MacOS/Tom",
            FirewallDirection.Inbound, out var failure), failure);

        var (executable, arguments) = Assert.Single(runner.Calls);
        Assert.Equal("/usr/bin/osascript", executable);
        Assert.Equal(
            [
                "-e",
                "do shell script \"/usr/libexec/ApplicationFirewall/socketfilterfw '--add' " +
                "'/Applications/Tom & Jerry (beta) $HOME `x`.app' && " +
                "/usr/libexec/ApplicationFirewall/socketfilterfw '--blockapp' " +
                "'/Applications/Tom & Jerry (beta) $HOME `x`.app'\" with administrator privileges",
            ], arguments);
    }

    [Fact]
    public void Root_runs_socketfilterfw_directly_and_marks_the_entry_as_helms()
    {
        var runner = new RecordingRunner
        {
            Answer = args => args[0] == "--listapps"
                ? new CommandResult(0, ListApps, "")
                : new CommandResult(0, "", ""),
        };
        var firewall = Create(runner, isRoot: true);

        Assert.True(firewall.TryBlockProgram("/usr/local/bin/node", FirewallDirection.Inbound, out _));

        Assert.Equal(
            [
                "/usr/libexec/ApplicationFirewall/socketfilterfw --add /usr/local/bin/node",
                "/usr/libexec/ApplicationFirewall/socketfilterfw --blockapp /usr/local/bin/node",
            ], runner.Calls.Select(c => c.Executable + " " + string.Join(' ', c.Arguments)));
        var rules = firewall.GetRules();
        var node = rules.Single(r => r.Program == "/usr/local/bin/node");
        Assert.Equal("alf:/usr/local/bin/node", node.Id);
        Assert.Equal("node", node.Name);
        Assert.Equal(FirewallAction.Block, node.Action);
        Assert.Equal(FirewallDirection.Inbound, node.Direction);
        Assert.True(node.CreatedByHelm);
        Assert.False(rules.Single(r => r.Name == "Dropbox.app").CreatedByHelm);

        Assert.True(firewall.TryRemoveRule(node.Id, out _));
        Assert.Equal("--remove /usr/local/bin/node", string.Join(' ', runner.Calls[^1].Arguments));
    }

    [Fact]
    public void Outbound_bad_paths_and_unlisted_entries_are_refused_without_a_command()
    {
        var runner = new RecordingRunner { Answer = _ => new CommandResult(0, ListApps, "") };
        var firewall = Create(runner, isRoot: false);

        Assert.False(firewall.TryBlockProgram("/usr/local/bin/node", FirewallDirection.Outbound, out var failure));
        Assert.Equal(MacFirewall.InboundOnly, failure);
        Assert.False(firewall.TryBlockProgram("/usr/local/bin/node'; rm -rf ~; '", FirewallDirection.Inbound,
            out failure));
        Assert.NotNull(failure);
        Assert.False(firewall.TryRemoveRule("nft:inet:filter:input:3", out _));
        Assert.Empty(runner.Calls);

        // A valid path that is not in the list (only ids from GetRules are accepted).
        Assert.False(firewall.TryRemoveRule("alf:/usr/bin/ls", out failure));
        Assert.Contains("no entry", failure, StringComparison.Ordinal);
        Assert.Equal("--listapps", Assert.Single(runner.Calls).Arguments[0]);
    }

    [Fact]
    public void Cancelled_prompt_is_explained()
    {
        var runner = new RecordingRunner
        {
            Answer = _ => new CommandResult(1, "", "0:84: execution error: User canceled. (-128)"),
        };

        Assert.False(Create(runner, isRoot: false).TryBlockProgram("/usr/local/bin/node", FirewallDirection.Inbound,
            out var failure));
        Assert.Contains("cancelled", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void Info_reports_state_and_notes()
    {
        var runner = new RecordingRunner
        {
            Answer = args => args[0] switch
            {
                "--getglobalstate" => new CommandResult(0, "Firewall is enabled. (State = 1)\n", ""),
                "--getblockall" => new CommandResult(0, "Firewall has block all state set to disabled.\n", ""),
                "--getstealthmode" => new CommandResult(0, "Firewall stealth mode is on\n", ""),
                _ => CommandResult.NotRun("unexpected"),
            },
        };

        var info = Create(runner, isRoot: false).GetInfo();

        Assert.Equal("macOS Application Firewall", info.Name);
        Assert.True(info.Enabled);
        Assert.True(info.CanModify);
        Assert.False(info.CanListBlocked);
        Assert.Contains(MacFirewall.InboundOnly, info.Notes);
        Assert.Contains(info.Notes, n => n.StartsWith("Stealth mode is on", StringComparison.Ordinal));
        Assert.DoesNotContain(info.Notes, n => n.Contains("Block all", StringComparison.Ordinal));
        Assert.Contains(info.Notes, n => n.Contains("administrator password", StringComparison.Ordinal));

        var unknown = Create(new RecordingRunner { Answer = _ => CommandResult.NotRun("missing") }, false).GetInfo();
        Assert.Null(unknown.Enabled);
    }

    [Theory]
    [InlineData("/Applications/Safari.app/Contents/MacOS/Safari", "/Applications/Safari.app")]
    [InlineData("/usr/local/bin/node", null)]
    public void Executables_inside_bundles_block_the_bundle(string program, string? expected) =>
        Assert.Equal(expected, MacFirewall.BundleOf(program));

    private static MacFirewall Create(ICommandRunner runner, bool isRoot) => new(runner, isRoot, Exists, IsBundle);

    private static bool Exists(string path) => path is "/usr/local/bin/node" or "/usr/bin/ls";

    private static bool IsBundle(string path) => path is "/Applications/Visual Studio Code.app"
        or "/Applications/Safari.app" or "/Applications/Dropbox.app"
        or "/Applications/Tom & Jerry (beta) $HOME `x`.app";

    private sealed class RecordingRunner : ICommandRunner
    {
        public List<(string Executable, string[] Arguments)> Calls { get; } = [];

        public Func<IReadOnlyList<string>, CommandResult> Answer { get; init; } = _ => new CommandResult(0, "", "");

        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add((executable, [.. arguments]));
            return Answer(arguments);
        }
    }
}
