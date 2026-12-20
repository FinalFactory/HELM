using System.Runtime.Versioning;
using System.Security;
using Helm.Core.Network;
using Microsoft.Win32;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Firewall;

/// <summary>
/// Windows Defender Firewall: state and rules from the registry (readable without elevation), HELM's block rules
/// through <c>netsh advfirewall</c>, and recently blocked connections from the Windows Filtering Platform.
/// </summary>
/// <remarks>
/// <para>
/// State: <c>EnableFirewall</c> of the domain, private ("Standard") and public profiles under
/// <c>HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy</c>; a group policy value under
/// <c>HKLM\SOFTWARE\Policies\Microsoft\WindowsFirewall</c> wins. Rules: the local store (<c>…\FirewallRules</c>) and
/// the group policy store, parsed by <see cref="FirewallRuleText"/>; indirect names (<c>@FirewallAPI.dll,-32765</c>)
/// are resolved with <c>SHLoadIndirectString</c> and cached (the raw text stays when they cannot be resolved).
/// </para>
/// <para>
/// Changes: <see cref="TryBlockProgram"/> adds <c>HELM: block app.exe (out)</c> (or enables it again when it was
/// disabled) and <see cref="TryRemoveRule"/> deletes a rule by that name, both through
/// <see cref="IFirewallCommandRunner"/> (netsh; one UAC prompt per change when HELM is not elevated). Only rules whose name starts with <c>HELM: </c> can be removed. A rule id is the rule
/// name, which is what netsh deletes by.
/// </para>
/// <para>
/// Blocked connections need elevation (WFP net events); without it <see cref="FirewallInfo.CanListBlocked"/> is
/// false and the list is empty. Thread-safe; modifying calls block until netsh (and the user) are done.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsFirewall : IFirewall
{
    internal const string PolicyKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
    internal const string GroupPolicyKey = @"SOFTWARE\Policies\Microsoft\WindowsFirewall";

    private static readonly (string Key, string Name)[] Profiles =
    [
        ("DomainProfile", "domain"),
        ("StandardProfile", "private"),
        ("PublicProfile", "public"),
    ];

    private readonly IFirewallCommandRunner _runner;
    private readonly bool _elevated;
    private readonly Func<string, bool>? _fileExists;
    private readonly Func<IReadOnlyList<FirewallRule>>? _readRules;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string?> _resolvedNames = new(StringComparer.OrdinalIgnoreCase);
    private bool? _canListBlocked;
    private uint _blockedError;

    /// <param name="runner">Runs netsh.</param>
    /// <param name="elevated">Whether HELM runs elevated (decides blocked-connection listing and the notes).</param>
    /// <param name="fileExists">Test hook for program validation.</param>
    /// <param name="readRules">Test hook replacing the registry rule store.</param>
    public WindowsFirewall(IFirewallCommandRunner runner, bool elevated, Func<string, bool>? fileExists = null,
        Func<IReadOnlyList<FirewallRule>>? readRules = null)
    {
        _runner = runner;
        _elevated = elevated;
        _fileExists = fileExists;
        _readRules = readRules;
    }

    public FirewallInfo GetInfo()
    {
        var notes = new List<string>();
        var states = ReadProfileStates();
        bool? enabled = states.All(static s => s.Enabled is null) ? null : states.Any(static s => s.Enabled == true);
        var off = states.Where(static s => s.Enabled == false).Select(static s => s.Name).ToList();
        if (off.Count is > 0 and < 3)
        {
            notes.Add("Off for the " + string.Join(" and ", off) + " profile" + (off.Count > 1 ? "s." : "."));
        }

        if (!_elevated)
        {
            notes.Add("Blocking or unblocking an app asks for administrator permission (one prompt per change).");
        }

        var canListBlocked = CanListBlocked();
        if (!canListBlocked)
        {
            notes.Add(_elevated
                ? "Blocked connections cannot be read from the Windows Filtering Platform (error " +
                  _blockedError.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")."
                : "Listing blocked connections needs HELM running as administrator (or the HELM service).");
        }

        return new FirewallInfo("Windows Defender Firewall", enabled, CanModify: true, canListBlocked, notes);
    }

    public IReadOnlyList<FirewallRule> GetRules()
    {
        if (_readRules is not null)
        {
            return _readRules();
        }

        var rules = new List<FirewallRule>();
        ReadRules(rules, Registry.LocalMachine, PolicyKey + @"\FirewallRules", local: true);
        ReadRules(rules, Registry.LocalMachine, GroupPolicyKey + @"\FirewallRules", local: false);
        return rules;
    }

    public IReadOnlyList<BlockedConnection> GetBlockedConnections(DateTimeOffset since)
    {
        if (!CanListBlocked())
        {
            return [];
        }

        var blocked = new List<BlockedConnection>();
        return WfpNetEvents.TryRead(since, blocked, out _) ? blocked : [];
    }

    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        if (!NetshCommands.TryValidateProgram(program, out var path, out failure, _fileExists))
        {
            return false;
        }

        var rules = GetRules();
        for (var ordinal = 1; ordinal < 100; ordinal++)
        {
            var name = NetshCommands.RuleName(path, direction, ordinal);
            var same = rules.Where(r => string.Equals(r.Name, name, StringComparison.Ordinal)).ToList();
            bool Blocks(FirewallRule r) => r.Action == FirewallAction.Block && r.Direction == direction &&
                string.Equals(r.Program, path, StringComparison.OrdinalIgnoreCase);
            if (same.Exists(r => r.Enabled && Blocks(r)))
            {
                failure = null;
                return true; // already blocked by HELM: nothing to do, no prompt
            }

            if (same.Count > 0 && same.TrueForAll(r => r.CreatedByHelm && Blocks(r)))
            {
                // HELM's rule for exactly this program exists but was disabled (wf.msc): turn it back on. Only when
                // the name is this program's alone, because netsh enables every rule with that name.
                return _runner.TryRun(NetshCommands.EnableRule(name), out failure);
            }

            if (same.Count == 0)
            {
                // A name another program already uses would make removing one remove both (netsh deletes by name).
                return _runner.TryRun(NetshCommands.AddBlockRule(name, path, direction), out failure);
            }
        }

        failure = "Too many HELM rules with this program name.";
        return false;
    }

    public bool TryRemoveRule(string id, out string? failure)
    {
        if (!NetshCommands.IsSafeName(id))
        {
            failure = "Only rules HELM created (named 'HELM: …') can be removed here.";
            return false;
        }

        if (!GetRules().Any(r => r.CreatedByHelm && string.Equals(r.Id, id, StringComparison.Ordinal)))
        {
            failure = $"There is no HELM rule named '{id}'.";
            return false;
        }

        return _runner.TryRun(NetshCommands.DeleteRule(id), out failure);
    }

    /// <summary>The profile states; a group policy value overrides the local one.</summary>
    internal static List<(string Name, bool? Enabled)> ReadProfileStates()
    {
        var states = new List<(string, bool?)>();
        foreach (var (key, name) in Profiles)
        {
            var value = ReadDword(GroupPolicyKey + "\\" + key, "EnableFirewall") ??
                ReadDword(PolicyKey + "\\" + key, "EnableFirewall");
            states.Add((name, value is null ? null : value != 0));
        }

        return states;
    }

    private bool CanListBlocked()
    {
        if (!_elevated)
        {
            return false;
        }

        lock (_lock)
        {
            if (_canListBlocked is null)
            {
                _canListBlocked = WfpNetEvents.CanRead(out var error);
                _blockedError = error;
            }

            return _canListBlocked.Value;
        }
    }

    private void ReadRules(List<FirewallRule> rules, RegistryKey root, string path, bool local)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            if (key is null)
            {
                return;
            }

            foreach (var valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is not string text ||
                    FirewallRuleText.Parse(text, ResolveName, Environment.ExpandEnvironmentVariables) is not { } rule)
                {
                    continue;
                }

                // Group policy rules cannot be removed through the local store, whatever their name says.
                rules.Add(local || !rule.CreatedByHelm ? rule : rule with { CreatedByHelm = false });
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // An unreadable store lists nothing; the other one still counts.
        }
    }

    private string? ResolveName(string indirect)
    {
        lock (_lock)
        {
            if (_resolvedNames.TryGetValue(indirect, out var cached))
            {
                return cached;
            }

            var resolved = LoadIndirectString(indirect);
            _resolvedNames[indirect] = resolved;
            return resolved;
        }
    }

    private static unsafe string? LoadIndirectString(string indirect)
    {
        const int Capacity = 1024;
        var buffer = stackalloc char[Capacity];
        if (SHLoadIndirectString(indirect, buffer, Capacity, null) != 0)
        {
            return null;
        }

        var text = new ReadOnlySpan<char>(buffer, Capacity);
        var end = text.IndexOf('\0');
        return end > 0 ? new string(text[..end]) : null;
    }

    private static int? ReadDword(string path, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue(name) is int value ? value : null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
