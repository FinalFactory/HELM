using System.Globalization;
using Helm.App.ViewModels.SystemLists;
using Helm.Core.SystemInfo;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>One program that starts at login.</summary>
public sealed class StartupRowViewModel(StartupItem item)
{
    public StartupItem Item { get; } = item ?? throw new ArgumentNullException(nameof(item));

    public string Name => Item.Name;

    public string Command => Item.Command;

    public string Location => Item.Location;

    /// <summary>"user" or "all users".</summary>
    public string ScopeText => Item.Scope == StartupScope.User ? "user" : "all users";

    /// <summary>"enabled" or "disabled".</summary>
    public string StateText => Item.Enabled ? "enabled" : "disabled";

    public bool IsEnabled => Item.Enabled;

    /// <summary>Entries may share a name in different places; name and location identify one.</summary>
    internal string Key => Item.Name + "\u001F" + Item.Location;
}

/// <summary>
/// System → Startup: the programs that start at login (Windows Run keys and the Startup folder, XDG autostart, macOS
/// launch agents), with where each is registered, for whom, and whether it is enabled. Read-only in this version.
/// </summary>
public sealed partial class StartupPageViewModel : SystemListPageViewModel<StartupItem, StartupRowViewModel>
{
    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="background">Runs the reads off the UI thread; null uses the thread pool (tests run them inline).</param>
    public StartupPageViewModel(IHelmSession session, Action<Action>? post = null, Action<Action>? background = null)
        : base("startup", "Startup", session, post, background,
            [("name", "NAME", false), ("state", "STATE", false), ("scope", "FOR", false), ("location", "LOCATION", false),
                ("command", "COMMAND", false)], "name")
    {
    }

    public ListColumnViewModel NameColumn => Columns[0];
    public ListColumnViewModel StateColumn => Columns[1];
    public ListColumnViewModel ScopeColumn => Columns[2];
    public ListColumnViewModel LocationColumn => Columns[3];
    public ListColumnViewModel CommandColumn => Columns[4];

    public bool HasSelection => SelectedRow is not null;

    /// <summary>Startup entries change rarely; they are read when the page is shown and every 30 s while it is.</summary>
    protected override TimeSpan RefreshInterval => TimeSpan.FromSeconds(30);

    protected override string UnsupportedText =>
        "Startup programs cannot be listed here: HELM has no startup list for this platform yet, or the collector it " +
        "is connected to is an older version without one.";

    protected override IReadOnlyList<StartupItem>? Fetch() => Session.GetStartupItems();

    protected override StartupRowViewModel CreateRow(StartupItem item, StartupRowViewModel? previous) => new(item);

    protected override string ItemKey(StartupItem item) => item.Name + "\u001F" + item.Location;

    protected override string RowKey(StartupRowViewModel row) => row.Key;

    protected override bool Matches(StartupRowViewModel row, string filter) =>
        row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.Command.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.Location.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.StateText.Equals(filter, StringComparison.OrdinalIgnoreCase);

    protected override int Compare(StartupRowViewModel a, StartupRowViewModel b, string column) => column switch
    {
        // Enabled first: what actually runs at the next login.
        "state" => b.IsEnabled.CompareTo(a.IsEnabled),
        "scope" => a.Item.Scope.CompareTo(b.Item.Scope),
        "location" => string.Compare(a.Location, b.Location, StringComparison.OrdinalIgnoreCase),
        "command" => string.Compare(a.Command, b.Command, StringComparison.OrdinalIgnoreCase),
        _ => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
    };

    protected override string Count(IReadOnlyList<StartupRowViewModel> all, int shown, bool filtered) =>
        (filtered ? shown.ToString(CultureInfo.InvariantCulture) + " of " : "") +
        all.Count.ToString(CultureInfo.InvariantCulture) + (all.Count == 1 ? " program · " : " programs · ") +
        all.Count(static r => r.IsEnabled).ToString(CultureInfo.InvariantCulture) + " enabled";

    protected override void OnSelectionChanged() => OnPropertyChanged(nameof(HasSelection));
}
