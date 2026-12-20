using Helm.Core.Network;
using Helm.Platform.Linux.Firewall;
using Helm.Platform.Linux.SystemInfo;
using Helm.Platform.Linux.Tests.SystemInfo;

namespace Helm.Platform.Linux.Tests.Firewall;

/// <summary>
/// nft/ufw output captured in the .NET SDK container (nftables 1.0.9, ufw 0.36.2, rules added inside the container's
/// own network namespace) and the firewall front-end on a scripted command runner.
/// </summary>
public sealed class LinuxFirewallTests
{
    [Fact]
    public void Nft_ruleset_gives_allow_and_block_rules_of_input_and_output_chains()
    {
        var rules = NftRulesetParser.Parse(Text("nft-ruleset.json"));

        Assert.Equal(4, rules.Count);
        var blockedPort = rules.Single(r => r.Id == "nft:inet:helmtest:output:3");
        Assert.Equal("blocked port", blockedPort.Name); // The rule's comment.
        Assert.Equal(FirewallDirection.Outbound, blockedPort.Direction);
        Assert.Equal(FirewallAction.Block, blockedPort.Action);
        Assert.Equal("TCP", blockedPort.Protocol);
        Assert.Null(blockedPort.LocalPorts); // dport of an outbound rule is the remote port.
        Assert.True(blockedPort.Enabled);
        Assert.False(blockedPort.CreatedByHelm);
        Assert.Null(blockedPort.Program);

        var source = rules.Single(r => r.Id == "nft:inet:helmtest:input:4");
        Assert.Equal("ip saddr 10.1.2.3 drop", source.Name);
        Assert.Equal(FirewallDirection.Inbound, source.Direction);
        Assert.Equal("10.1.2.3", source.RemoteAddresses);
        Assert.Equal("Any", source.Protocol);

        var set = rules.Single(r => r.Id == "nft:inet:helmtest:input:7");
        Assert.Equal("tcp dport { 22, 443 } accept", set.Name);
        Assert.Equal(FirewallAction.Allow, set.Action);
        Assert.Equal("{ 22, 443 }", set.LocalPorts);

        Assert.Equal("meta skuid 1000 accept", rules.Single(r => r.Id == "nft:inet:helmtest:output:5").Name);
    }

    [Fact]
    public void Nft_rules_in_jumped_to_chains_inherit_the_direction()
    {
        // ufw on iptables-nft: INPUT (hook input) → ufw-before-input → … → ufw-user-input.
        var rules = NftRulesetParser.Parse(Text("nft-ufw-ruleset.json"));

        var ssh = rules.Single(r => r.Id == "nft:ip:filter:ufw-user-input:146");
        Assert.Equal(FirewallDirection.Inbound, ssh.Direction);
        Assert.Equal(FirewallAction.Allow, ssh.Action);
        Assert.Equal("22", ssh.LocalPorts);
        Assert.Equal("TCP", ssh.Protocol);

        var lan = rules.Single(r => r.Id == "nft:ip:filter:ufw-user-input:149");
        Assert.Equal("192.168.1.0/24", lan.RemoteAddresses);

        var output = rules.Single(r => r.Id == "nft:ip:filter:ufw-user-output:147");
        Assert.Equal(FirewallDirection.Outbound, output.Direction);
        Assert.Equal(FirewallAction.Block, output.Action);
        Assert.Equal("10.0.0.5", output.RemoteAddresses);

        // Forwarding chains are not this machine's traffic.
        Assert.DoesNotContain(rules, r => r.Id.Contains("forward", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rules, r => r.Id.StartsWith("nft:ip6:filter:ufw6-user-input:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("nft-ruleset.json", true)] // Drop rules in the input and output chains.
    [InlineData("nft-ufw-ruleset.json", true)] // ufw: input policy drop.
    [InlineData("nft-chains.json", true)] // A filter input chain with policy drop.
    [InlineData("nft-debian-default-ruleset.json", false)] // Debian's stock nftables.conf: accept, no rules.
    [InlineData("nft-docker-ruleset.json", false)] // Docker on iptables-nft: nat output chain, forward drop only.
    public void Nft_filters_only_with_a_drop_policy_or_drop_rule_for_this_machines_traffic(string fixture,
        bool expected) => Assert.Equal(expected, NftRulesetParser.Filters(Text(fixture)));

    [Theory]
    [InlineData("""{"nftables": [{"chain": {"family": "inet", "table": "t", "name": "in", "type": "filter", "hook": "input", "policy": "accept"}}, {"chain": {"family": "inet", "table": "t", "name": "mine"}}, {"rule": {"family": "inet", "table": "t", "chain": "in", "expr": [{"jump": {"target": "mine"}}]}}, {"rule": {"family": "inet", "table": "t", "chain": "mine", "expr": [{"reject": null}]}}]}""", true)]
    [InlineData("""{"nftables": [{"chain": {"family": "inet", "table": "t", "name": "out", "type": "nat", "hook": "output", "policy": "drop"}}]}""", false)]
    [InlineData("""{"nftables": [{"chain": {"family": "inet", "table": "t", "name": "mine"}}, {"rule": {"family": "inet", "table": "t", "chain": "mine", "expr": [{"drop": null}]}}]}""", false)]
    [InlineData("{}", false)]
    public void Nft_drop_rules_count_only_when_reachable_from_an_input_or_output_filter_chain(string json,
        bool expected) => Assert.Equal(expected, NftRulesetParser.Filters(json));

    [Fact]
    public void Root_with_plain_nftables_that_filters_nothing_is_not_enabled()
    {
        var runner = new ScriptedRunner()
            .OnOutput(["-j", "list", "ruleset"], Text("nft-docker-ruleset.json"));
        var firewall = Create(runner, "nowhere", isRoot: true, "/usr/sbin/nft");

        Assert.False(firewall.GetInfo().Enabled);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"nftables\": {}}")]
    [InlineData("{\"nftables\": [{\"rule\": {\"family\": \"inet\", \"table\": \"t\", \"chain\": \"nowhere\", \"expr\": [{\"drop\": null}]}}]}")]
    public void Nft_output_without_usable_rules_gives_none(string json) => Assert.Empty(NftRulesetParser.Parse(json));

    [Fact]
    public void Ufw_numbered_status_gives_rules_with_local_and_remote_sides()
    {
        var rules = UfwOutputParser.ParseNumbered(Text("ufw-numbered.txt"));

        Assert.Equal(6, rules.Count);
        Assert.Equal(["ufw:1", "ufw:2", "ufw:3", "ufw:4", "ufw:5", "ufw:6"], rules.Select(r => r.Id));

        var ssh = rules[0];
        Assert.Equal(FirewallDirection.Inbound, ssh.Direction);
        Assert.Equal(FirewallAction.Allow, ssh.Action);
        Assert.Equal("TCP", ssh.Protocol);
        Assert.Equal("22", ssh.LocalPorts);
        Assert.Null(ssh.RemoteAddresses);
        Assert.Equal("22/tcp ALLOW IN Anywhere", ssh.Name);

        var outbound = rules[1];
        Assert.Equal(FirewallDirection.Outbound, outbound.Direction);
        Assert.Equal(FirewallAction.Block, outbound.Action);
        Assert.Equal("10.0.0.5", outbound.RemoteAddresses);
        Assert.Null(outbound.LocalPorts);
        Assert.Equal("TCP", outbound.Protocol);

        var lan = rules[3];
        Assert.Equal("192.168.1.0/24", lan.RemoteAddresses);
        Assert.Equal("Any", lan.Protocol);
        Assert.Equal("22", rules[4].LocalPorts); // "(v6)" dropped.
    }

    [Fact]
    public void Ufw_comments_limits_profiles_interfaces_and_forwarding()
    {
        var rules = UfwOutputParser.ParseNumbered(Text("ufw-numbered-mixed.txt"));

        Assert.Equal(["ufw:1", "ufw:2", "ufw:3", "ufw:4", "ufw:6"], rules.Select(r => r.Id));
        Assert.Equal("ssh from anywhere", rules[0].Name);
        Assert.Equal("OpenSSH", rules[0].LocalPorts);
        Assert.Equal(FirewallAction.Allow, rules[1].Action); // LIMIT allows, rate-limited.
        Assert.Equal("8000:8100", rules[1].LocalPorts);
        Assert.Equal("10.0.0.0/8", rules[1].RemoteAddresses);
        Assert.Null(rules[2].LocalPorts); // "Anywhere on eth1".
        Assert.Equal("203.0.113.7", rules[2].RemoteAddresses);
        Assert.Equal(FirewallAction.Block, rules[3].Action); // REJECT
        Assert.Equal(FirewallDirection.Outbound, rules[3].Direction);
        Assert.Equal("UDP", rules[3].Protocol);
        Assert.Equal("2001:db8::/32", rules[4].RemoteAddresses);
    }

    [Fact]
    public void Ufw_status_lines()
    {
        Assert.True(UfwOutputParser.ParseActive(Text("ufw-numbered.txt")));
        Assert.False(UfwOutputParser.ParseActive(Text("ufw-inactive.txt")));
        Assert.Null(UfwOutputParser.ParseActive("ERROR: You need to be root to run this script"));
        Assert.Empty(UfwOutputParser.ParseNumbered(Text("ufw-inactive.txt")));
        Assert.Equal("Default: deny (incoming), allow (outgoing), deny (routed)",
            UfwOutputParser.ParseDefaults(Text("ufw-verbose.txt")));
    }

    [Fact]
    public void Unprivileged_ufw_reads_its_state_from_the_config_and_runs_nothing()
    {
        var runner = new ScriptedRunner();
        var firewall = Create(runner, "etc-enabled", isRoot: false, "/usr/sbin/ufw", "/usr/sbin/nft");

        var info = firewall.GetInfo();
        var rules = firewall.GetRules();

        Assert.Equal("ufw", info.Name);
        Assert.True(info.Enabled);
        Assert.False(info.CanModify);
        Assert.False(info.CanListBlocked);
        Assert.Contains(LinuxFirewall.NeedsRoot, info.Notes);
        Assert.Contains(LinuxFirewall.NotPerProgram, info.Notes);
        Assert.Contains(LinuxFirewall.NoBlockedList, info.Notes);
        Assert.Empty(rules);
        Assert.Empty(runner.Calls);

        Assert.False(Create(runner, "etc-disabled", isRoot: false, "/usr/sbin/ufw").GetInfo().Enabled);
        Assert.Null(Create(runner, "nowhere", isRoot: false, "/usr/sbin/ufw").GetInfo().Enabled);
    }

    [Fact]
    public void Root_with_ufw_lists_its_numbered_rules_and_defaults()
    {
        var runner = new ScriptedRunner()
            .OnOutput(["status", "numbered"], Text("ufw-numbered.txt"))
            .OnOutput(["status", "verbose"], Text("ufw-verbose.txt"));
        var firewall = Create(runner, "etc-enabled", isRoot: true, "/usr/sbin/ufw", "/usr/sbin/nft");

        var info = firewall.GetInfo();
        var rules = firewall.GetRules();

        Assert.True(info.Enabled);
        Assert.Contains("Default: deny (incoming), allow (outgoing), deny (routed)", info.Notes);
        Assert.DoesNotContain(LinuxFirewall.NeedsRoot, info.Notes);
        Assert.Equal(6, rules.Count);
        Assert.All(runner.Calls, c => Assert.Equal("/usr/sbin/ufw", c.Executable));
    }

    [Fact]
    public void Root_with_plain_nftables_lists_the_ruleset()
    {
        var runner = new ScriptedRunner()
            .OnOutput(["-j", "list", "ruleset"], Text("nft-ruleset.json"));
        var firewall = Create(runner, "nowhere", isRoot: true, "/usr/sbin/nft");

        Assert.Equal("nftables", firewall.GetInfo().Name);
        Assert.True(firewall.GetInfo().Enabled);
        Assert.Equal(4, firewall.GetRules().Count);
        Assert.Equal(["-j", "list", "ruleset"], runner.Calls.Last().Arguments);
    }

    [Fact]
    public void Failing_or_garbage_nft_output_gives_no_rules()
    {
        var denied = new ScriptedRunner().On(["-j", "list", "ruleset"],
            new CommandResult(1, "", Text("nft-unpriv.txt")));
        Assert.Empty(Create(denied, "nowhere", isRoot: true, "/usr/sbin/nft").GetRules());

        var garbage = new ScriptedRunner().OnOutput(["-j", "list", "ruleset"], "{ not json");
        Assert.Empty(Create(garbage, "nowhere", isRoot: true, "/usr/sbin/nft").GetRules());
    }

    [Fact]
    public void Firewalld_and_nftables_state_come_from_systemctl()
    {
        var runner = new ScriptedRunner().OnOutput(["is-active", "firewalld"], "active\n");
        var firewalld = Create(runner, "nowhere", isRoot: false, "/usr/sbin/firewalld", "/usr/bin/systemctl");

        Assert.Equal("firewalld", firewalld.GetInfo().Name);
        Assert.True(firewalld.GetInfo().Enabled);
        Assert.Equal("/usr/bin/systemctl", runner.Calls[0].Executable);
        Assert.Equal(["--no-pager", "--", "is-active", "firewalld"], runner.Calls[0].Arguments);

        var inactive = new ScriptedRunner().On(["is-active", "nftables"], new CommandResult(3, "inactive\n", ""));
        // Not loaded by the nftables service: rules may still come from elsewhere, so unknown rather than "off".
        Assert.Null(Create(inactive, "nowhere", isRoot: false, "/usr/sbin/nft", "/usr/bin/systemctl").GetInfo()
            .Enabled);
    }

    [Fact]
    public void Blocking_a_program_is_explained_and_never_runs_a_command()
    {
        var runner = new ScriptedRunner();
        var firewall = Create(runner, "etc-enabled", isRoot: true, "/usr/sbin/ufw", "/usr/sbin/nft");

        Assert.False(firewall.TryBlockProgram("/usr/bin/firefox; rm -rf /", FirewallDirection.Outbound,
            out var failure));
        Assert.Equal(LinuxFirewall.NotPerProgram, failure);
        Assert.False(firewall.TryRemoveRule("ufw:1", out failure));
        Assert.Contains("does not create firewall rules", failure, StringComparison.Ordinal);
        Assert.Empty(firewall.GetBlockedConnections(DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void No_firewall_tool_means_no_firewall()
    {
        Assert.Null(LinuxFirewall.TryCreate(new LinuxPlatformOptions { EtcRoot = "/nowhere" }, new ScriptedRunner(),
            isRoot: true, _ => false));
        var firewall = LinuxFirewall.TryCreate(new LinuxPlatformOptions(), new ScriptedRunner(), isRoot: false,
            path => path == "/sbin/nft");
        Assert.NotNull(firewall);
        Assert.Equal(FirewallTools.Nft, firewall.Tools);
    }

    private static LinuxFirewall Create(ICommandRunner runner, string etc, bool isRoot, params string[] files) =>
        new(runner, Path.Combine(FixtureDirectory, etc), isRoot, files.Contains);

    private static string FixtureDirectory => Path.Combine(AppContext.BaseDirectory, "Fixtures", "firewall");

    private static string Text(string name) => File.ReadAllText(Path.Combine(FixtureDirectory, name));
}
