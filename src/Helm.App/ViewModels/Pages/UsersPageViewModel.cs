using System.Globalization;
using Helm.App.Formatting;
using Helm.App.ViewModels.SystemLists;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>One logged-on user session.</summary>
public sealed class UserRowViewModel
{
    public UserRowViewModel(UserSession session, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
        LogonText = session.LogonTime is { } logon
            ? ValueFormatter.FormatMoment(logon, now) + " · " + ValueFormatter.FormatAgo(now - logon)
            : SensorFormatter.NotAvailable;
    }

    public UserSession Session { get; }

    /// <summary>"DOMAIN\user", or the user alone.</summary>
    public string UserText => string.IsNullOrEmpty(Session.Domain) ? Session.UserName
        : Session.Domain + "\\" + Session.UserName;

    /// <summary>As the OS reports it, lower case ("active", "disconnected").</summary>
    public string StateText => Session.State.Length > 0 ? Session.State.ToLowerInvariant() : SensorFormatter.NotAvailable;

    public bool IsActive => Session.State.Equals("Active", StringComparison.OrdinalIgnoreCase);

    public string SessionText => Session.SessionId is { } id
        ? id.ToString(CultureInfo.InvariantCulture)
        : SensorFormatter.NotAvailable;

    public string TerminalText => string.IsNullOrEmpty(Session.Terminal) ? SensorFormatter.NotAvailable : Session.Terminal;

    /// <summary>"07:48:10 · 3 h ago", with the date when not today.</summary>
    public string LogonText { get; }

    internal string Key => UserText + "\u001F" + SessionText + "\u001F" + TerminalText;
}

/// <summary>
/// System → Users: who is logged on (console, remote desktop, terminals), with the session state and logon time.
/// Read-only.
/// </summary>
public sealed partial class UsersPageViewModel : SystemListPageViewModel<UserSession, UserRowViewModel>
{
    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="background">Runs the reads off the UI thread; null uses the thread pool (tests run them inline).</param>
    public UsersPageViewModel(IHelmSession session, Action<Action>? post = null, Action<Action>? background = null)
        : base("users", "Users", session, post, background,
            [("user", "USER", false), ("state", "STATE", false), ("session", "SESSION", false),
                ("terminal", "TERMINAL", false), ("logon", "LOGON", true)], "user")
    {
    }

    public ListColumnViewModel UserColumn => Columns[0];
    public ListColumnViewModel StateColumn => Columns[1];
    public ListColumnViewModel SessionColumn => Columns[2];
    public ListColumnViewModel TerminalColumn => Columns[3];
    public ListColumnViewModel LogonColumn => Columns[4];

    protected override TimeSpan RefreshInterval => TimeSpan.FromSeconds(10);

    protected override string UnsupportedText =>
        "Logged-on users cannot be listed here: HELM has no session list for this platform yet, or the collector it " +
        "is connected to is an older version without one.";

    protected override IReadOnlyList<UserSession>? Fetch() => Session.GetUserSessions();

    protected override UserRowViewModel CreateRow(UserSession item, UserRowViewModel? previous)
    {
        var latest = Session.Latest;
        return new UserRowViewModel(item, latest.Sequence > 0 ? latest.Time : DateTimeOffset.UtcNow);
    }

    protected override string ItemKey(UserSession item) =>
        (string.IsNullOrEmpty(item.Domain) ? item.UserName : item.Domain + "\\" + item.UserName) + "\u001F" +
        (item.SessionId is { } id ? id.ToString(CultureInfo.InvariantCulture) : SensorFormatter.NotAvailable) +
        "\u001F" + (string.IsNullOrEmpty(item.Terminal) ? SensorFormatter.NotAvailable : item.Terminal);

    protected override string RowKey(UserRowViewModel row) => row.Key;

    protected override bool Matches(UserRowViewModel row, string filter) =>
        row.UserText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.StateText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.TerminalText.Contains(filter, StringComparison.OrdinalIgnoreCase);

    protected override int Compare(UserRowViewModel a, UserRowViewModel b, string column) => column switch
    {
        // Active sessions first.
        "state" => b.IsActive.CompareTo(a.IsActive) is var active and not 0 ? active
            : string.Compare(a.StateText, b.StateText, StringComparison.OrdinalIgnoreCase),
        "session" => (a.Session.SessionId ?? -1).CompareTo(b.Session.SessionId ?? -1),
        "terminal" => string.Compare(a.TerminalText, b.TerminalText, StringComparison.OrdinalIgnoreCase),
        "logon" => Nullable.Compare(a.Session.LogonTime, b.Session.LogonTime),
        _ => string.Compare(a.UserText, b.UserText, StringComparison.OrdinalIgnoreCase),
    };

    protected override string Count(IReadOnlyList<UserRowViewModel> all, int shown, bool filtered) =>
        (filtered ? shown.ToString(CultureInfo.InvariantCulture) + " of " : "") +
        all.Count.ToString(CultureInfo.InvariantCulture) + (all.Count == 1 ? " session · " : " sessions · ") +
        all.Count(static r => r.IsActive).ToString(CultureInfo.InvariantCulture) + " active";
}
