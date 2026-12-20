using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Network;

namespace Helm.App.ViewModels.Network;

/// <summary>
/// The Firewall view of Network activity: which firewall, whether it filters, what HELM cannot do here and why; the
/// rules HELM created (or all rules), each HELM rule removable; and recently blocked connections where they can be
/// listed. Filled from the page's scans; the removal itself goes through the page's confirmation.
/// </summary>
public sealed partial class FirewallPanelViewModel : ObservableObject
{
    private readonly Action<FirewallRuleRowViewModel> _remove;
    private IReadOnlyList<FirewallRuleRowViewModel> _allRules = [];
    private bool _rulesUnreadable;

    internal FirewallPanelViewModel(Action<FirewallRuleRowViewModel> remove)
    {
        _remove = remove;
    }

    /// <summary>The session offers a firewall at all (false: the panel explains instead).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnavailable))]
    public partial bool HasFirewall { get; private set; }

    public bool IsUnavailable => !HasFirewall;

    /// <summary>"Windows Defender Firewall", "nftables", …</summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    /// <summary>"on", "off" or "state unknown".</summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsOn { get; private set; }

    [ObservableProperty]
    public partial bool IsOff { get; private set; }

    /// <summary>HELM can add and remove rules here (it may still need an elevation prompt).</summary>
    [ObservableProperty]
    public partial bool CanModify { get; private set; }

    /// <summary>What is limited and why, from the firewall.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotes))]
    public partial IReadOnlyList<string> Notes { get; private set; } = [];

    public bool HasNotes => Notes.Count > 0;

    /// <summary>Show every rule instead of only HELM's.</summary>
    [ObservableProperty]
    public partial bool ShowAllRules { get; set; }

    /// <summary>The shown rules: HELM's, or all.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRules))]
    public partial IReadOnlyList<FirewallRuleRowViewModel> Rules { get; private set; } = [];

    public bool HasRules => Rules.Count > 0;

    /// <summary>"2 HELM rules · 418 in total".</summary>
    [ObservableProperty]
    public partial string RuleCountText { get; private set; } = "";

    /// <summary>Why the rule list is empty or missing, or empty when it shows rules.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRulesMessage))]
    public partial string RulesMessage { get; private set; } = "";

    public bool HasRulesMessage => RulesMessage.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBlocked))]
    public partial IReadOnlyList<BlockedRowViewModel> Blocked { get; private set; } = [];

    public bool HasBlocked => Blocked.Count > 0;

    /// <summary>"5 in the last 24 h", or empty.</summary>
    [ObservableProperty]
    public partial string BlockedCountText { get; private set; } = "";

    /// <summary>Why no blocked connections are listed (cannot be listed, could not be read, none), or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBlockedMessage))]
    public partial string BlockedMessage { get; private set; } = "";

    public bool HasBlockedMessage => BlockedMessage.Length > 0;

    /// <summary>All rules from the last read (HELM's and others).</summary>
    internal IReadOnlyList<FirewallRule> AllRules { get; private set; } = [];

    /// <summary>Enabled HELM block rules: what makes an application "blocked".</summary>
    internal IEnumerable<FirewallRule> HelmBlockRules =>
        AllRules.Where(static r => r.CreatedByHelm && r.Enabled && r.Action == FirewallAction.Block);

    internal void Apply(FirewallInfo? info, IReadOnlyList<FirewallRule>? rules, IReadOnlyList<BlockedRowViewModel>? blocked,
        string rangeText)
    {
        HasFirewall = info is not null;
        if (info is null)
        {
            Name = "";
            Notes = [];
            CanModify = false;
            AllRules = [];
            _allRules = [];
            _rulesUnreadable = false;
            Rebuild();
            Blocked = [];
            BlockedCountText = "";
            BlockedMessage = "";
            return;
        }

        Name = info.Name;
        IsOn = info.Enabled == true;
        IsOff = info.Enabled == false;
        StateText = info.Enabled switch { true => "on", false => "off", _ => "state unknown" };
        CanModify = info.CanModify;
        // The note on blocked connections shows where they would be listed, not twice.
        var blockedNote = info.CanListBlocked ? null
            : info.Notes.FirstOrDefault(static n => n.Contains("blocked", StringComparison.OrdinalIgnoreCase));
        Notes = [.. info.Notes.Where(n => !ReferenceEquals(n, blockedNote))];

        AllRules = rules ?? [];
        _allRules = [.. AllRules.Select(r => new FirewallRuleRowViewModel(r, _remove))];
        _rulesUnreadable = rules is null;
        Rebuild();

        if (!info.CanListBlocked)
        {
            Blocked = [];
            BlockedCountText = "";
            BlockedMessage = blockedNote ?? "Blocked connections cannot be listed here.";
        }
        else if (blocked is null)
        {
            Blocked = [];
            BlockedCountText = "";
            BlockedMessage = "The blocked connections could not be read.";
        }
        else
        {
            Blocked = blocked;
            BlockedCountText = blocked.Count.ToString(CultureInfo.InvariantCulture) + " in the " + rangeText;
            BlockedMessage = blocked.Count == 0 ? "Nothing was blocked in the " + rangeText + "." : "";
        }
    }

    partial void OnShowAllRulesChanged(bool value) => Rebuild();

    private void Rebuild()
    {
        var helm = _allRules.Count(static r => r.IsHelm);
        Rules = ShowAllRules ? [.. _allRules.OrderByDescending(static r => r.IsHelm).ThenBy(static r => r.Name, StringComparer.OrdinalIgnoreCase)]
            : [.. _allRules.Where(static r => r.IsHelm).OrderBy(static r => r.Name, StringComparer.OrdinalIgnoreCase)];
        RuleCountText = HasFirewall
            ? helm.ToString(CultureInfo.InvariantCulture) + (helm == 1 ? " HELM rule · " : " HELM rules · ") +
              _allRules.Count.ToString(CultureInfo.InvariantCulture) + " in total"
            : "";
        RulesMessage = _rulesUnreadable ? "The firewall rules could not be read."
            : Rules.Count > 0 || !HasFirewall ? ""
            : ShowAllRules ? "The firewall has no rules."
            : "HELM has not added any rules. Block an application from the Apps view.";
    }
}
