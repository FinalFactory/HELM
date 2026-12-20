using Helm.Core.Network;
using Helm.Platform.Windows.Firewall;

namespace Helm.Platform.Windows.Tests.Firewall;

public class FirewallRuleTextTests
{
    [Fact]
    public void Parses_a_rule_netsh_created_for_helm()
    {
        var rule = FirewallRuleText.Parse(
            @"v2.33|Action=Block|Active=TRUE|Dir=Out|App=C:\Tools\app.exe|Name=HELM: block app.exe (out)|");

        Assert.NotNull(rule);
        Assert.Equal("HELM: block app.exe (out)", rule.Id);
        Assert.Equal("HELM: block app.exe (out)", rule.Name);
        Assert.True(rule.Enabled);
        Assert.Equal(FirewallDirection.Outbound, rule.Direction);
        Assert.Equal(FirewallAction.Block, rule.Action);
        Assert.Equal(@"C:\Tools\app.exe", rule.Program);
        Assert.Equal("Any", rule.Protocol);
        Assert.Null(rule.LocalPorts);
        Assert.Null(rule.RemoteAddresses);
        Assert.True(rule.CreatedByHelm);
    }

    [Fact]
    public void Parses_a_windows_rule_with_indirect_name_ports_and_addresses()
    {
        // A rule from this machine's store (Windows 11 26200).
        const string Text = @"v2.33|Action=Allow|Active=FALSE|Dir=Out|Protocol=6|Profile=Public|RPort=2869|" +
            @"RA4=LocalSubnet|RA6=LocalSubnet|App=%SystemRoot%\system32\svchost.exe|Svc=fdphost|" +
            @"Name=@FirewallAPI.dll,-32765|Desc=@FirewallAPI.dll,-32768|EmbedCtxt=@FirewallAPI.dll,-32752|";

        var rule = FirewallRuleText.Parse(Text, n => n == "@FirewallAPI.dll,-32765" ? "Network Discovery (UPnPHost-Out)" : null,
            p => p.Replace("%SystemRoot%", @"C:\Windows", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(rule);
        Assert.Equal("Network Discovery (UPnPHost-Out)", rule.Name);
        Assert.False(rule.Enabled);
        Assert.Equal(FirewallAction.Allow, rule.Action);
        Assert.Equal(@"C:\Windows\system32\svchost.exe", rule.Program);
        Assert.Equal("TCP", rule.Protocol);
        Assert.Equal("LocalSubnet,LocalSubnet", rule.RemoteAddresses);
        Assert.False(rule.CreatedByHelm);
    }

    [Fact]
    public void An_unresolvable_indirect_name_stays_raw()
    {
        var rule = FirewallRuleText.Parse("v2.10|Action=Allow|Dir=In|Name=@missing.dll,-1|", _ => null);
        Assert.Equal("@missing.dll,-1", rule!.Name);
        Assert.False(rule.Enabled); // no Active field
    }

    [Fact]
    public void Repeated_and_range_keys_are_joined()
    {
        var rule = FirewallRuleText.Parse(
            "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=5353|LPort=5355|LPort2_10=6000-6010|" +
            "RA42=10.0.0.1-10.0.0.9|RA62=fe80::1-fe80::9|RMauth=x|Name=multi|");

        Assert.Equal("UDP", rule!.Protocol);
        Assert.Equal("5353,5355,6000-6010", rule.LocalPorts);
        Assert.Equal("10.0.0.1-10.0.0.9,fe80::1-fe80::9", rule.RemoteAddresses);
        Assert.Equal(FirewallDirection.Inbound, rule.Direction);
    }

    [Theory]
    [InlineData("v2.33|Action=Block|Active=TRUE|Name=no direction|")]
    [InlineData("v2.33|Dir=In|Active=TRUE|Name=no action|")]
    [InlineData("v2.33|Action=Explode|Dir=In|Name=unknown action|")]
    [InlineData("")]
    [InlineData("garbage")]
    public void Rules_without_direction_or_action_are_skipped(string text) =>
        Assert.Null(FirewallRuleText.Parse(text));

    [Fact]
    public void Bypass_counts_as_allow_and_helm_prefix_is_case_sensitive()
    {
        var rule = FirewallRuleText.Parse("v2.33|Action=ByPass|Active=TRUE|Dir=In|Name=helm: lookalike|");
        Assert.Equal(FirewallAction.Allow, rule!.Action);
        Assert.False(rule.CreatedByHelm);
    }

    [Theory]
    [InlineData(null, "Any")]
    [InlineData("6", "TCP")]
    [InlineData("17", "UDP")]
    [InlineData("1", "ICMPv4")]
    [InlineData("58", "ICMPv6")]
    [InlineData("132", "132")]
    public void Protocol_numbers_get_their_names(string? protocol, string expected) =>
        Assert.Equal(expected, FirewallRuleText.ProtocolText(protocol));
}
