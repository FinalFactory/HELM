using System.Globalization;
using System.Text;
using System.Text.Json;
using Helm.Core.Network;

namespace Helm.Platform.Linux.Firewall;

/// <summary>
/// Parses <c>nft -j list ruleset</c> (libnftables JSON schema 1, nftables 0.9.3+) into the rules that allow or block
/// traffic to or from this machine: rules in base chains hooked at <c>input</c> or <c>output</c>, and in the chains
/// those jump to (how ufw, firewalld and most hand-written rulesets are built). Forwarding, NAT and rules without
/// an accept/drop/reject verdict are left out. Uses <see cref="JsonDocument"/> (no reflection, AOT-safe).
/// </summary>
internal static class NftRulesetParser
{
    public static IReadOnlyList<FirewallRule> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("nftables", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        // Pass 1: base chains and their hooks; jumps between chains.
        var hooks = new Dictionary<string, string>(StringComparer.Ordinal);
        var jumps = new List<(string From, string To)>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("chain", out var chain) && Text(chain, "hook") is { } hook)
            {
                hooks[ChainKey(chain, "name")] = hook;
            }
            else if (item.TryGetProperty("rule", out var rule) && rule.TryGetProperty("expr", out var expr) &&
                     expr.ValueKind == JsonValueKind.Array)
            {
                foreach (var statement in expr.EnumerateArray())
                {
                    foreach (var verb in (ReadOnlySpan<string>)["jump", "goto"])
                    {
                        if (statement.TryGetProperty(verb, out var target) && Text(target, "target") is { } to)
                        {
                            jumps.Add((ChainKey(rule, "chain"), Key(rule, to)));
                        }
                    }
                }
            }
        }

        // A regular chain inherits the hook of the chains that jump to it (input/output only; a chain reached from
        // both is ambiguous and keeps the first).
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (from, to) in jumps)
            {
                if (hooks.TryGetValue(from, out var hook) && hooks.TryAdd(to, hook))
                {
                    changed = true;
                }
            }
        }

        // Pass 2: the rules.
        var rules = new List<FirewallRule>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("rule", out var rule) &&
                hooks.TryGetValue(ChainKey(rule, "chain"), out var hook) &&
                hook is "input" or "output" &&
                TryParseRule(rule, hook == "input" ? FirewallDirection.Inbound : FirewallDirection.Outbound) is
                    { } parsed)
            {
                rules.Add(parsed);
            }
        }

        return rules;
    }

    /// <summary>
    /// Whether the ruleset filters this machine's own traffic at all: a <c>type filter</c> base chain hooked at
    /// <c>input</c> or <c>output</c> has policy drop, or a rule in it or in a chain it jumps to has a drop/reject
    /// verdict. Base chains with policy accept and no such rule (Debian's stock <c>nftables.conf</c>, the chains
    /// iptables-nft creates for Docker or libvirt), nat/route chains and forwarding chains do not count.
    /// </summary>
    public static bool Filters(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("nftables", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var jumps = new List<(string From, string To)>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("chain", out var chain) && Text(chain, "type") == "filter" &&
                Text(chain, "hook") is "input" or "output")
            {
                if (Text(chain, "policy") == "drop")
                {
                    return true;
                }

                reachable.Add(ChainKey(chain, "name"));
            }
            else if (item.TryGetProperty("rule", out var rule) && rule.TryGetProperty("expr", out var expr) &&
                     expr.ValueKind == JsonValueKind.Array)
            {
                foreach (var statement in expr.EnumerateArray())
                {
                    foreach (var verb in (ReadOnlySpan<string>)["jump", "goto"])
                    {
                        if (statement.TryGetProperty(verb, out var target) && Text(target, "target") is { } to)
                        {
                            jumps.Add((ChainKey(rule, "chain"), Key(rule, to)));
                        }
                    }
                }
            }
        }

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (from, to) in jumps)
            {
                if (reachable.Contains(from) && reachable.Add(to))
                {
                    changed = true;
                }
            }
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("rule", out var rule) && reachable.Contains(ChainKey(rule, "chain")) &&
                rule.TryGetProperty("expr", out var expr) && expr.ValueKind == JsonValueKind.Array)
            {
                foreach (var statement in expr.EnumerateArray())
                {
                    // iptables-nft writes an iptables REJECT target as an "xt" statement.
                    if (statement.ValueKind == JsonValueKind.Object &&
                        (statement.TryGetProperty("drop", out _) || statement.TryGetProperty("reject", out _) ||
                         (statement.TryGetProperty("xt", out var xt) && Text(xt, "type") == "target" &&
                          Text(xt, "name") == "REJECT")))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static FirewallRule? TryParseRule(JsonElement rule, FirewallDirection direction)
    {
        if (!rule.TryGetProperty("expr", out var expr) || expr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        FirewallAction? action = null;
        string? protocol = null;
        string? localPorts = null;
        string? remoteAddresses = null;
        var text = new StringBuilder();
        foreach (var statement in expr.EnumerateArray())
        {
            if (statement.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var property in statement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "accept":
                        action = FirewallAction.Allow;
                        Append(text, "accept");
                        break;
                    case "drop" or "reject":
                        action = FirewallAction.Block;
                        Append(text, property.Name);
                        break;
                    case "match":
                        var (left, field, value) = DescribeMatch(property.Value);
                        Append(text, Operator(property.Value) is { } op ? $"{left} {op} {value}" : $"{left} {value}");
                        if (field.Protocol is "tcp" or "udp" or "sctp")
                        {
                            protocol = field.Protocol.ToUpperInvariant();
                        }
                        else if (left == "meta l4proto")
                        {
                            protocol = value.ToUpperInvariant();
                        }

                        var localPort = direction == FirewallDirection.Inbound ? "dport" : "sport";
                        var remoteAddress = direction == FirewallDirection.Inbound ? "saddr" : "daddr";
                        if (field.Name == localPort)
                        {
                            localPorts = value;
                        }
                        else if (field.Name == remoteAddress)
                        {
                            remoteAddresses = value;
                        }

                        break;
                    case "counter" or "log" or "limit" or "comment":
                        break;
                    default:
                        // jump, goto, return, ct state, nat, … : not an allow/block rule of its own.
                        if (property.Name is "jump" or "goto" or "return" or "queue")
                        {
                            return null;
                        }

                        break;
                }
            }
        }

        if (action is null)
        {
            return null;
        }

        var comment = Text(rule, "comment");
        var handle = rule.TryGetProperty("handle", out var h) && h.ValueKind == JsonValueKind.Number
            ? h.GetInt64().ToString(CultureInfo.InvariantCulture)
            : "?";
        var id = $"nft:{Text(rule, "family")}:{Text(rule, "table")}:{Text(rule, "chain")}:{handle}";
        return new FirewallRule(id, comment ?? text.ToString(), Enabled: true, direction, action.Value,
            Program: null, protocol ?? "Any", localPorts, remoteAddresses, CreatedByHelm: false);
    }

    /// <summary>"tcp dport", "ip saddr", "meta skuid", "ct state" and the value text ("8080", "{ 22, 443 }").</summary>
    private static (string Left, (string? Protocol, string? Name) Field, string Value) DescribeMatch(JsonElement match)
    {
        string left = "?";
        (string?, string?) field = (null, null);
        if (match.TryGetProperty("left", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            if (l.TryGetProperty("payload", out var payload))
            {
                field = (Text(payload, "protocol"), Text(payload, "field"));
                left = $"{field.Item1} {field.Item2}";
            }
            else if (l.TryGetProperty("meta", out var meta))
            {
                left = $"meta {Text(meta, "key")}";
            }
            else if (l.TryGetProperty("ct", out var ct))
            {
                left = $"ct {Text(ct, "key")}";
            }
        }

        var value = match.TryGetProperty("right", out var right) ? Value(right) : "?";
        return (left, field, value);
    }

    private static string? Operator(JsonElement match) =>
        Text(match, "op") is { } op && op is not "==" and not "in" ? op : null;

    private static string Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(Value)),
        JsonValueKind.Object when value.TryGetProperty("set", out var set) => "{ " + Value(set) + " }",
        JsonValueKind.Object when value.TryGetProperty("range", out var range) &&
            range.ValueKind == JsonValueKind.Array && range.GetArrayLength() == 2 =>
            $"{Value(range[0])}-{Value(range[1])}",
        JsonValueKind.Object when value.TryGetProperty("prefix", out var prefix) =>
            $"{Text(prefix, "addr")}/{(prefix.TryGetProperty("len", out var len) ? len.GetRawText() : "?")}",
        _ => value.GetRawText(),
    };

    private static void Append(StringBuilder text, string part)
    {
        if (text.Length > 0)
        {
            text.Append(' ');
        }

        text.Append(part);
    }

    private static string ChainKey(JsonElement element, string nameProperty) =>
        Key(element, Text(element, nameProperty) ?? "");

    private static string Key(JsonElement element, string chain) =>
        $"{Text(element, "family")}\u0001{Text(element, "table")}\u0001{chain}";

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>Parses <c>ufw status numbered</c> and <c>ufw status verbose</c> (ufw 0.36).</summary>
internal static class UfwOutputParser
{
    private static readonly System.Buffers.SearchValues<char> PortCharacters =
        System.Buffers.SearchValues.Create("0123456789,:");

    /// <summary>"Status: active" → true, "Status: inactive" → false, otherwise null.</summary>
    public static bool? ParseActive(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        foreach (var line in Lines(output))
        {
            if (line.StartsWith("Status:", StringComparison.Ordinal))
            {
                return line["Status:".Length..].Trim() switch
                {
                    "active" => true,
                    "inactive" => false,
                    _ => null,
                };
            }
        }

        return null;
    }

    /// <summary>The "Default: deny (incoming), allow (outgoing), …" line of the verbose status, or null.</summary>
    public static string? ParseDefaults(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return Lines(output).FirstOrDefault(l => l.StartsWith("Default:", StringComparison.Ordinal))?.Trim();
    }

    /// <summary>
    /// The numbered rules: "[ 2] 10.0.0.5 443/tcp   DENY OUT    Anywhere   (out)". Columns are found from the
    /// header ("To", "Action", "From"). Inbound rules have the local side in "To"; outbound ones (OUT) in "From".
    /// Forwarding rules (FWD) are left out. Ids are the rule numbers, which shift when a rule is deleted.
    /// </summary>
    public static IReadOnlyList<FirewallRule> ParseNumbered(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var rules = new List<FirewallRule>();
        int actionColumn = -1, fromColumn = -1;
        foreach (var line in Lines(output))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("To ", StringComparison.Ordinal) &&
                line.Contains("Action", StringComparison.Ordinal))
            {
                actionColumn = line.IndexOf("Action", StringComparison.Ordinal);
                fromColumn = line.IndexOf("From", StringComparison.Ordinal);
                continue;
            }

            if (actionColumn < 0 || fromColumn <= actionColumn || !trimmed.StartsWith('[') ||
                line.Length <= fromColumn)
            {
                continue;
            }

            var close = line.IndexOf(']', StringComparison.Ordinal);
            if (close < 0 || close >= actionColumn ||
                !int.TryParse(line.AsSpan(line.IndexOf('[', StringComparison.Ordinal) + 1,
                    close - line.IndexOf('[', StringComparison.Ordinal) - 1).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            var to = line[(close + 1)..actionColumn].Trim();
            var actionText = line[actionColumn..fromColumn].Trim();
            var from = line[fromColumn..].Trim();
            var comment = (string?)null;
            var hash = from.IndexOf(" # ", StringComparison.Ordinal);
            if (hash >= 0)
            {
                comment = from[(hash + 3)..].Trim();
                from = from[..hash].Trim();
            }

            if (from.EndsWith("(out)", StringComparison.Ordinal))
            {
                from = from[..^"(out)".Length].Trim();
            }

            var actionParts = actionText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (actionParts.Length == 0)
            {
                continue;
            }

            FirewallAction action;
            switch (actionParts[0])
            {
                case "ALLOW" or "LIMIT":
                    action = FirewallAction.Allow;
                    break;
                case "DENY" or "REJECT":
                    action = FirewallAction.Block;
                    break;
                default:
                    continue;
            }

            var directionText = actionParts.Length > 1 ? actionParts[1] : "IN";
            if (directionText is not ("IN" or "OUT"))
            {
                continue; // FWD: routed traffic, not this machine's.
            }

            var direction = directionText == "OUT" ? FirewallDirection.Outbound : FirewallDirection.Inbound;
            var local = direction == FirewallDirection.Inbound ? to : from;
            var remote = direction == FirewallDirection.Inbound ? from : to;
            var (_, localPort, localProtocol) = SplitEndpoint(local);
            var (remoteAddress, _, remoteProtocol) = SplitEndpoint(remote);
            var name = comment ?? $"{to} {actionText} {from}";
            rules.Add(new FirewallRule(
                "ufw:" + number.ToString(CultureInfo.InvariantCulture), name, Enabled: true, direction, action,
                Program: null, localProtocol ?? remoteProtocol ?? "Any", localPort, remoteAddress,
                CreatedByHelm: false));
        }

        return rules;
    }

    /// <summary>
    /// "10.0.0.5 443/tcp" → (10.0.0.5, 443, TCP); "22/tcp (v6)" → (null, 22, TCP); "Anywhere (v6)" → (null, …);
    /// "192.168.1.0/24" → (192.168.1.0/24, null, null). An application profile name ("OpenSSH") is kept as the port.
    /// </summary>
    internal static (string? Address, string? Port, string? Protocol) SplitEndpoint(string text)
    {
        var parts = text.Replace("(v6)", "", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && parts[0] == "Anywhere")
        {
            parts.RemoveAt(0);
            if (parts.Count > 0 && parts[0] == "on")
            {
                parts.RemoveRange(0, Math.Min(2, parts.Count)); // "Anywhere on eth0"
            }
        }

        string? address = null, port = null, protocol = null;
        foreach (var part in parts)
        {
            // Ports: "443", "8000:8100", "80,443" with an optional "/tcp" or "/udp"; addresses have dots or colons
            // and are not only digits, commas and colons.
            var slash = part.LastIndexOf('/');
            var hasProtocol = slash > 0 && part[(slash + 1)..] is "tcp" or "udp";
            var portText = hasProtocol ? part[..slash] : part;
            var isPorts = portText.Length > 0 && !portText.AsSpan().ContainsAnyExcept(PortCharacters);
            if (isPorts || hasProtocol)
            {
                port = portText;
                protocol = hasProtocol ? part[(slash + 1)..].ToUpperInvariant() : protocol;
            }
            else if (part.Contains('.', StringComparison.Ordinal) || part.Contains(':', StringComparison.Ordinal))
            {
                address = part;
            }
            else
            {
                port = part; // An application profile ("OpenSSH").
            }
        }

        return (address, port, protocol);
    }

    private static string[] Lines(string output) =>
        output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}
