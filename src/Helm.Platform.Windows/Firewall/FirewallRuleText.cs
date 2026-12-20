using Helm.Core.Network;

namespace Helm.Platform.Windows.Firewall;

/// <summary>
/// Parses the rule strings Windows Defender Firewall keeps under
/// <c>HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules</c> (and the
/// group policy store), for example
/// <c>v2.33|Action=Block|Active=TRUE|Dir=Out|Protocol=6|App=C:\x\app.exe|Name=HELM: block app.exe (out)|</c>.
/// Pure functions, testable on any OS.
/// </summary>
/// <remarks>
/// Keys may repeat (several <c>LPort</c>, <c>RA4</c>); repeated values are joined with commas. Port ranges and
/// address ranges have their own keys (<c>LPort2_10</c>, <c>RA42</c>) and are joined in too. A missing
/// <c>Protocol</c> means any protocol. <c>Name</c> and <c>App</c> may be indirect (<c>@FirewallAPI.dll,-32765</c>)
/// or contain environment variables; the caller passes resolvers for both.
/// </remarks>
internal static class FirewallRuleText
{
    /// <summary>The prefix of every rule HELM creates; only such rules can be removed from HELM.</summary>
    public const string HelmPrefix = "HELM: ";

    /// <summary>Parses one rule; null when it lacks a direction or an action (not a filtering rule HELM can show).</summary>
    /// <param name="text">The registry value.</param>
    /// <param name="resolveName">Resolves an indirect name ("@dll,-id"); returns null when it cannot.</param>
    /// <param name="expandPath">Expands environment variables in a program path.</param>
    public static FirewallRule? Parse(string text, Func<string, string?>? resolveName = null,
        Func<string, string>? expandPath = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        string? action = null, active = null, direction = null, protocol = null, app = null, name = null;
        string? localPorts = null, remoteAddresses = null;
        foreach (var range in text.AsSpan().Split('|'))
        {
            var field = text.AsSpan()[range];
            var equals = field.IndexOf('=');
            if (equals <= 0)
            {
                continue; // the version ("v2.33") and the empty tail
            }

            var key = field[..equals];
            var value = field[(equals + 1)..].ToString();
            if (key.Equals("Action", StringComparison.OrdinalIgnoreCase))
            {
                action = value;
            }
            else if (key.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                active = value;
            }
            else if (key.Equals("Dir", StringComparison.OrdinalIgnoreCase))
            {
                direction = value;
            }
            else if (key.Equals("Protocol", StringComparison.OrdinalIgnoreCase))
            {
                protocol = value;
            }
            else if (key.Equals("App", StringComparison.OrdinalIgnoreCase))
            {
                app = value;
            }
            else if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                name = value;
            }
            else if (key.StartsWith("LPort", StringComparison.OrdinalIgnoreCase))
            {
                localPorts = Join(localPorts, value);
            }
            else if (IsRemoteAddressKey(key))
            {
                remoteAddresses = Join(remoteAddresses, value);
            }
        }

        if (ParseDirection(direction) is not { } dir || ParseAction(action) is not { } act)
        {
            return null;
        }

        var displayName = name is null ? string.Empty : name;
        if (displayName.StartsWith('@') && resolveName?.Invoke(displayName) is { Length: > 0 } resolved)
        {
            displayName = resolved;
        }

        var program = app is null ? null : expandPath?.Invoke(app) ?? app;
        // The id removes the rule through netsh (by name), as HELM's own rules are removed.
        return new FirewallRule(displayName, displayName, string.Equals(active, "TRUE", StringComparison.OrdinalIgnoreCase),
            dir, act, program, ProtocolText(protocol), localPorts, remoteAddresses,
            displayName.StartsWith(HelmPrefix, StringComparison.Ordinal));
    }

    /// <summary>IANA protocol number as the firewall UI names it; null (any) when the rule has no protocol.</summary>
    public static string ProtocolText(string? protocol) => protocol switch
    {
        null or "" => "Any",
        "6" => "TCP",
        "17" => "UDP",
        "1" => "ICMPv4",
        "58" => "ICMPv6",
        "2" => "IGMP",
        "41" => "IPv6",
        "47" => "GRE",
        _ => protocol,
    };

    private static FirewallDirection? ParseDirection(string? value) => value?.ToUpperInvariant() switch
    {
        "IN" => FirewallDirection.Inbound,
        "OUT" => FirewallDirection.Outbound,
        _ => null,
    };

    private static FirewallAction? ParseAction(string? value) => value?.ToUpperInvariant() switch
    {
        "BLOCK" => FirewallAction.Block,
        // "ByPass" is "allow if secure" (authenticated IPsec traffic may pass).
        "ALLOW" or "BYPASS" => FirewallAction.Allow,
        _ => null,
    };

    /// <summary>RA4, RA6, RA42, RA62 (address lists and ranges); not RMauth/RUAuth and friends.</summary>
    private static bool IsRemoteAddressKey(ReadOnlySpan<char> key) =>
        key.Length > 2 && key.StartsWith("RA", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(key[2]);

    private static string Join(string? existing, string value) => existing is null ? value : existing + "," + value;
}
