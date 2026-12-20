using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.Network;
using Helm.App.ViewModels.Palette;
using Helm.App.ViewModels.SystemLists;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Pages;

/// <summary>The three views of Network activity.</summary>
public enum ActivityView
{
    Apps,
    Connections,
    Firewall,
}

/// <summary>How far back the Network activity page looks.</summary>
public enum ActivityRange
{
    Hour,
    Day,

    /// <summary>As far as the history reaches.</summary>
    Max,
}

/// <summary>A firewall change waiting for confirmation.</summary>
/// <param name="Block">True to block <see cref="Program"/>; false to remove <see cref="Rules"/>.</param>
/// <param name="AppName">What the user reads.</param>
/// <param name="Program">The executable to block, or the program of the rules to remove.</param>
/// <param name="Rules">The HELM rules to remove (empty for a block).</param>
public sealed record FirewallChange(bool Block, string AppName, string? Program, IReadOnlyList<FirewallRule> Rules);

/// <summary>
/// Analyze → Network activity, GlassWire-style: which applications use the network now and over the range (1 h, 24 h,
/// as far as the history reaches) with their traffic and remote endpoints; every socket open now; and the firewall,
/// with "Block app" and "Remove block" behind a confirmation.
/// </summary>
/// <remarks>
/// Everything is read off the UI thread, at most one scan at a time: when the page is shown, on Refresh, after a
/// firewall change, and every scan interval while it is shown; nothing while it is hidden. A scan reads the activity
/// history (apps, the selected app's log and traffic), the open sockets and, when the Firewall view needs them, the
/// firewall's state, rules and blocked connections. Remote host names are resolved in the background and cached.
/// Per-app rates come from the process list (the page asks for the fast one while visible, where traffic is
/// measured). What a platform cannot measure is a dash and a calm note, never zero.
/// </remarks>
public sealed partial class ActivityPageViewModel : PageViewModel, ITimeAxisMode
{
    /// <summary>The sparkline window of the app rows.</summary>
    public static readonly TimeSpan SparkWindow = TimeSpan.FromMinutes(5);

    /// <summary>Apps that get a sparkline (the busiest); the rest show none.</summary>
    public const int MaxSparklines = 60;

    /// <summary>
    /// Sockets and log entries the details of one application list at most (the "System" group can hold hundreds of
    /// closing sockets); the Connections view lists all.
    /// </summary>
    public const int MaxDetailRows = 40;

    private readonly IHelmSession _session;
    private readonly Action<Action>? _post;
    private readonly Action<Action> _background;
    private readonly HostNameCache _names;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _processes;
    private readonly UiCoalescer _hosts;
    private readonly UiCoalescer _settings;
    private readonly ColumnSort _appSort;
    private readonly Dictionary<string, ActivityAppRowViewModel> _appRows = new(StringComparer.Ordinal);
    private DisplaySettings _display;
    private ValueFormatter _formatter;
    private List<ConnectionRowViewModel> _connectionRows = [];
    private bool _active;
    private bool _scanning;
    private bool _again;
    private bool _againFirewall;
    private bool _firewallRead;
    private bool _rebuilding;
    private int _detailGeneration;
    private DateTimeOffset _lastScan = DateTimeOffset.MinValue;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="background">Runs session reads and firewall changes off the UI thread; null uses the thread pool.</param>
    /// <param name="resolver">Reverse DNS; null uses the session's own (the demo's) or the system resolver.</param>
    public ActivityPageViewModel(IHelmSession session, Action<Action>? post = null, Action<Action>? background = null,
        IHostNameResolver? resolver = null)
        : base("activity", "Network activity")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _post = post;
        _background = background ?? (static work => ThreadPool.QueueUserWorkItem(static w => w(), work, false));
        _names = new HostNameCache(resolver ?? (session as IHostNameSource)?.HostNameResolver ?? DnsHostNameResolver.Instance,
            background);
        var settings = session.Settings;
        _display = settings.Display;
        _formatter = ValueFormatter.From(_display);
        Palette = new MetricPalette(_display);
        IsLogarithmic = _display.LogarithmicTimeByDefault;
        IsRecordingOff = !settings.Collection.NetworkActivity;
        Traffic = new TrafficSeries(session.History.Tiers);
        Axis = CreateAxis();
        FormatRate = value => _formatter.FormatNetworkRate(value).ToString();
        Connections = new ConnectionsTableViewModel();
        Firewall = new FirewallPanelViewModel(RequestRemove);
        _appSort = new ColumnSort(
        [
            ("app", "APP", false), ("receive", "RECEIVE", true), ("send", "SEND", true), ("range", "IN RANGE", true),
            ("remotes", "REMOTES", true),
        ], "range", RebuildApps);

        _samples = new UiCoalescer(OnSample, post);
        _processes = new UiCoalescer(UpdateRates, post);
        _hosts = new UiCoalescer(UpdateHosts, post);
        _settings = new UiCoalescer(OnSettingsChanged, post);
        _names.Resolved += _hosts.Request;
        session.SettingsChanged += _settings.Request;
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    // ---- view and range ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppsView), nameof(IsConnectionsView), nameof(IsFirewallView))]
    public partial ActivityView View { get; private set; }

    public bool IsAppsView => View == ActivityView.Apps;

    public bool IsConnectionsView => View == ActivityView.Connections;

    public bool IsFirewallView => View == ActivityView.Firewall;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHourRange), nameof(IsDayRange), nameof(IsMaxRange), nameof(RangeText),
        nameof(MaxRangeLabel))]
    public partial ActivityRange Range { get; private set; } = ActivityRange.Day;

    public bool IsHourRange => Range == ActivityRange.Hour;

    public bool IsDayRange => Range == ActivityRange.Day;

    public bool IsMaxRange => Range == ActivityRange.Max;

    /// <summary>How far back the range reaches.</summary>
    public TimeSpan RangeSpan => Range switch
    {
        ActivityRange.Hour => TimeSpan.FromHours(1),
        ActivityRange.Day => TimeSpan.FromHours(24),
        _ => HistoryReach(),
    };

    /// <summary>"last 24 h".</summary>
    public string RangeText => "last " + ValueFormatter.FormatAge(RangeSpan);

    /// <summary>"Max · 24 h": the label of the third range button.</summary>
    public string MaxRangeLabel => "Max · " + ValueFormatter.FormatAge(HistoryReach());

    // ---- graphs ----

    /// <summary>Per-app traffic for the graphs, refreshed by each scan.</summary>
    public TrafficSeries Traffic { get; }

    public GraphCursor Cursor { get; } = new();

    [ObservableProperty]
    public partial MetricPalette Palette { get; private set; }

    [ObservableProperty]
    public partial bool IsLogarithmic { get; set; }

    [ObservableProperty]
    public partial TimeAxis Axis { get; private set; }

    /// <summary>The time of the scan the graphs show (their right edge).</summary>
    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    public Func<double, string> FormatRate { get; }

    // ---- notes and state ----

    /// <summary>Per-app byte counts are measured here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrafficNote))]
    public partial bool MeasuresTraffic { get; private set; } = true;

    /// <summary>Why per-app traffic is a dash: platform and rights (from the session's diagnostics when it says).</summary>
    [ObservableProperty]
    public partial string TrafficNote { get; private set; } = "";

    /// <summary>The traffic note shows: traffic is not measured, and not because recording is off (that note says it).</summary>
    public bool HasTrafficNote => !MeasuresTraffic && !IsLoading && !IsRecordingOff;

    /// <summary>The platform lists sockets (false: "Connections cannot be listed on this platform").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionsNote))]
    public partial bool ListsConnections { get; private set; } = true;

    public const string ConnectionsUnavailableText = "Connections cannot be listed on this platform.";

    public bool HasConnectionsNote => !ListsConnections && !IsLoading;

    /// <summary>Recording is switched off in the settings: only what is open now is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrafficNote))]
    public partial bool IsRecordingOff { get; private set; }

    public const string RecordingOffText = "Network activity is not recorded: it is switched off in Settings → " +
        "Collection. Connections open now are still listed; the history, the connection log and per-app traffic are not.";

    /// <summary>The first scan is under way.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrafficNote), nameof(HasConnectionsNote), nameof(ShowsAppsMessage),
        nameof(AppsMessage))]
    public partial bool IsLoading { get; private set; } = true;

    /// <summary>Why the last scan failed (the OS or IPC message); null after a good one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    public bool HasError => ErrorText is not null;

    /// <summary>"scanned 14:03:12 · every 5 s".</summary>
    [ObservableProperty]
    public partial string ScanText { get; private set; } = "";

    // ---- apps ----

    public ListColumnViewModel AppColumn => _appSort["app"];
    public ListColumnViewModel ReceiveColumn => _appSort["receive"];
    public ListColumnViewModel SendColumn => _appSort["send"];
    public ListColumnViewModel RangeColumn => _appSort["range"];
    public ListColumnViewModel RemotesColumn => _appSort["remotes"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAppsMessage), nameof(AppsMessage))]
    public partial IReadOnlyList<ActivityAppRowViewModel> Apps { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(RequestBlockSelectedCommand), nameof(RequestUnblockSelectedCommand))]
    public partial ActivityAppRowViewModel? SelectedApp { get; set; }

    public bool HasSelection => SelectedApp is not null;

    /// <summary>"14 apps · 41 remote endpoints in the last 24 h".</summary>
    [ObservableProperty]
    public partial string AppCountText { get; private set; } = "";

    public bool ShowsAppsMessage => Apps.Count == 0;

    public string AppsMessage => IsLoading ? "Reading …"
        : !ListsConnections && !MeasuresTraffic ? ConnectionsUnavailableText
        : "No application used the network in the " + RangeText + ".";

    /// <summary>The selected app's sockets now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedConnections))]
    public partial IReadOnlyList<ConnectionRowViewModel> SelectedConnections { get; private set; } = [];

    public bool HasSelectedConnections => SelectedConnections.Count > 0;

    /// <summary>The selected app's remote endpoints over the range, newest first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedLog))]
    public partial IReadOnlyList<ConnectionLogRowViewModel> SelectedLog { get; private set; } = [];

    public bool HasSelectedLog => SelectedLog.Count > 0;

    /// <summary>"3 open now" for the selected app.</summary>
    [ObservableProperty]
    public partial string SelectedConnectionsText { get; private set; } = "";

    /// <summary>"12 endpoints in the last 24 h".</summary>
    [ObservableProperty]
    public partial string SelectedLogText { get; private set; } = "";

    // ---- connections and firewall ----

    public ConnectionsTableViewModel Connections { get; }

    public FirewallPanelViewModel Firewall { get; }

    // ---- firewall changes ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming), nameof(ConfirmTitle), nameof(ConfirmText), nameof(ConfirmButtonText),
        nameof(IsBlockConfirm), nameof(ElevationHint), nameof(ConfirmProgram))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmChangeCommand))]
    public partial FirewallChange? PendingChange { get; private set; }

    public bool IsConfirming => PendingChange is not null;

    public bool IsBlockConfirm => PendingChange is { Block: true };

    public string ConfirmTitle => PendingChange is { Block: true } ? "BLOCK APPLICATION" : "REMOVE BLOCK";

    public string ConfirmText => PendingChange switch
    {
        { Block: true } c => $"Block {c.AppName} from the network? {FirewallName()} gets a HELM rule for this " +
            "program that blocks the directions chosen below. Open connections may stay up until they close.",
        { } c => $"Remove the HELM block of {c.AppName}? " + (c.Rules.Count == 1
            ? $"The rule \"{c.Rules[0].Name}\" is deleted"
            : $"Its {c.Rules.Count.ToString(CultureInfo.InvariantCulture)} HELM rules are deleted") +
            " and the application can connect again.",
        _ => "",
    };

    /// <summary>What the confirmation says about rights: the system may ask for administrator rights, or refuse.</summary>
    public string ElevationHint => _session.Collector.IsElevated
        ? ""
        : _session.PlatformName == "windows"
            ? "HELM is not running as administrator: Windows asks for permission, and the change fails if you decline."
            : "HELM is not running as root: the system may ask for your password, or refuse.";

    public string ConfirmButtonText => PendingChange is { Block: true } ? "Block" : "Remove block";

    /// <summary>The program the change is about, shown on its own line.</summary>
    public string ConfirmProgram => PendingChange?.Program ?? "";

    /// <summary>Block outgoing connections (the default).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmChangeCommand))]
    public partial bool BlockOutbound { get; set; } = true;

    /// <summary>Also block incoming connections.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmChangeCommand))]
    public partial bool BlockInbound { get; set; }

    /// <summary>A change is running (it may wait for an elevation prompt).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmChangeCommand), nameof(RequestBlockSelectedCommand),
        nameof(RequestUnblockSelectedCommand), nameof(RequestBlockCommand))]
    public partial bool IsActing { get; private set; }

    /// <summary>Progress of the running change, then its result or the firewall's reason for refusing it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionMessage))]
    public partial string ActionMessage { get; private set; } = "";

    public bool HasActionMessage => ActionMessage.Length > 0;

    [ObservableProperty]
    public partial bool ActionFailed { get; private set; }

    /// <summary>The firewall can be changed from here (HELM sees one that allows it).</summary>
    public bool CanChangeFirewall => Firewall.HasFirewall && Firewall.CanModify;

    /// <summary>How many scans ran; tests use it to prove idleness when hidden.</summary>
    public int ScanCount { get; private set; }

    /// <summary>How often a scan runs while the page is shown (the network activity setting).</summary>
    public TimeSpan ScanInterval => ActivitySettings.ScanInterval(_session.Settings);

    public override void SetActive(bool active)
    {
        if (active == _active)
        {
            return;
        }

        _active = active;
        // Sockets are mapped to applications by pid with the latest process list: the fast list while the page is
        // shown, so a process that just started is named (not "PID n") and a reused pid is not attributed to the
        // application that had it before. The background list can be 30 s old.
        _session.ProcessesVisible = active;
        if (active)
        {
            _session.SampleArrived += _samples.Request;
            _session.ProcessesUpdated += _processes.Request;
            Refresh();
        }
        else
        {
            _session.SampleArrived -= _samples.Request;
            _session.ProcessesUpdated -= _processes.Request;
        }
    }

    /// <summary>Scans now (a scan under way is followed by one more). Also reads the firewall.</summary>
    [RelayCommand]
    public void Refresh() => Scan(firewall: true);

    /// <summary>Switches to a view (the palette's "Show open connections", "Show firewall").</summary>
    public void Show(ActivityView view) => View = view;

    [RelayCommand]
    private void ShowApps() => View = ActivityView.Apps;

    [RelayCommand]
    private void ShowConnections() => View = ActivityView.Connections;

    [RelayCommand]
    private void ShowFirewall() => View = ActivityView.Firewall;

    [RelayCommand]
    private void SetHourRange() => Range = ActivityRange.Hour;

    [RelayCommand]
    private void SetDayRange() => Range = ActivityRange.Day;

    [RelayCommand]
    private void SetMaxRange() => Range = ActivityRange.Max;

    [RelayCommand]
    private void SetLogarithmic() => IsLogarithmic = true;

    [RelayCommand]
    private void SetLinear() => IsLogarithmic = false;

    partial void OnViewChanged(ActivityView value)
    {
        if (value == ActivityView.Firewall && _active)
        {
            Scan(firewall: true);
        }
    }

    partial void OnRangeChanged(ActivityRange value)
    {
        Axis = CreateAxis();
        if (_active)
        {
            Scan(firewall: View == ActivityView.Firewall);
        }
    }

    partial void OnIsLogarithmicChanged(bool value) => Axis = CreateAxis();

    partial void OnSelectedAppChanged(ActivityAppRowViewModel? value)
    {
        if (_rebuilding)
        {
            return;
        }

        ShowSelectedConnections();
        SelectedLog = [];
        SelectedLogText = "";
        if (value is not null && _active)
        {
            LoadDetail(value.AppKey);
        }
    }

    // ---- firewall change commands ----

    private bool CanRequestBlock(ActivityAppRowViewModel? row) => row is { CanBlock: true } && !IsActing && CanChangeFirewall;

    /// <summary>"Block" on an app row: selects it and asks for confirmation.</summary>
    [RelayCommand(CanExecute = nameof(CanRequestBlock))]
    private void RequestBlock(ActivityAppRowViewModel? row)
    {
        if (row is not { Program: { } program })
        {
            return;
        }

        SelectedApp = row;
        ActionMessage = "";
        ActionFailed = false;
        BlockOutbound = true;
        BlockInbound = false;
        PendingChange = new FirewallChange(true, row.Name, program, []);
    }

    private bool CanBlockSelected() => CanRequestBlock(SelectedApp) && SelectedApp is { IsBlocked: false };

    [RelayCommand(CanExecute = nameof(CanBlockSelected))]
    private void RequestBlockSelected() => RequestBlock(SelectedApp);

    private bool CanUnblockSelected() => SelectedApp is { IsBlocked: true } && !IsActing && CanChangeFirewall;

    /// <summary>"Remove block" for the selected app: removes the HELM rules that block its program.</summary>
    [RelayCommand(CanExecute = nameof(CanUnblockSelected))]
    private void RequestUnblockSelected()
    {
        if (SelectedApp is not { Program: { } program } app)
        {
            return;
        }

        var rules = Firewall.HelmBlockRules.Where(r => SameProgram(r.Program, program)).ToList();
        if (rules.Count > 0)
        {
            ActionMessage = "";
            ActionFailed = false;
            PendingChange = new FirewallChange(false, app.Name, program, rules);
        }
    }

    /// <summary>"Remove" on a HELM rule of the Firewall view.</summary>
    private void RequestRemove(FirewallRuleRowViewModel row)
    {
        if (!row.IsHelm || IsActing)
        {
            return;
        }

        ActionMessage = "";
        ActionFailed = false;
        var name = row.Rule.Program is { Length: > 0 } program ? AppNameOf(program) : row.Name;
        PendingChange = new FirewallChange(false, name, row.Rule.Program, [row.Rule]);
    }

    [RelayCommand]
    private void CancelChange() => PendingChange = null;

    private bool CanConfirm() => PendingChange is { } change && !IsActing && (!change.Block || BlockOutbound || BlockInbound);

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void ConfirmChange()
    {
        if (PendingChange is not { } change)
        {
            return;
        }

        PendingChange = null;
        IsActing = true;
        ActionFailed = false;
        var outbound = BlockOutbound;
        var inbound = BlockInbound;
        ActionMessage = (change.Block ? "Blocking " : "Removing the block of ") + change.AppName + " …" +
            (_session.Collector.IsElevated ? "" : " Confirm the administrator prompt if the system shows one.");
        _background(() =>
        {
            var failures = new List<string>();
            if (change.Block)
            {
                foreach (var direction in Directions(outbound, inbound))
                {
                    var (ok, failure) = FirewallActions.BlockProgram(_session, change.Program!, direction);
                    if (!ok)
                    {
                        failures.Add(failure!);
                        break;
                    }
                }
            }
            else
            {
                foreach (var rule in change.Rules)
                {
                    var (ok, failure) = FirewallActions.RemoveRule(_session, rule.Id);
                    if (!ok)
                    {
                        failures.Add(failure!);
                        break;
                    }
                }
            }

            Post(() => ChangeDone(change, outbound, inbound, failures));
        });
    }

    private void ChangeDone(FirewallChange change, bool outbound, bool inbound, List<string> failures)
    {
        IsActing = false;
        ActionFailed = failures.Count > 0;
        ActionMessage = failures.Count > 0
            ? (change.Block ? "Could not block " : "Could not remove the block of ") + change.AppName + ": " + failures[0]
            : change.Block
                ? "Blocked " + change.AppName + " (" + DirectionsText(outbound, inbound) + ")."
                : "Removed the block of " + change.AppName + ".";
        Scan(firewall: true);
    }

    private static IEnumerable<FirewallDirection> Directions(bool outbound, bool inbound)
    {
        if (outbound)
        {
            yield return FirewallDirection.Outbound;
        }

        if (inbound)
        {
            yield return FirewallDirection.Inbound;
        }
    }

    private static string DirectionsText(bool outbound, bool inbound) =>
        outbound && inbound ? "outgoing and incoming" : outbound ? "outgoing" : "incoming";

    // ---- scanning ----

    private sealed record ScanRequest(DateTimeOffset Now, TimeSpan Span, bool Firewall, string? Selected);

    private sealed record ScanResult(
        ScanRequest Request,
        bool MeasuresTraffic,
        IReadOnlyList<AppTraffic> Apps,
        IReadOnlyList<NetworkConnection>? Connections,
        ProcessSnapshot Processes,
        Dictionary<SensorId, HistoryPoint[]> Series,
        IReadOnlyList<ConnectionLogEntry>? SelectedLog,
        FirewallInfo? FirewallInfo,
        IReadOnlyList<FirewallRule>? Rules,
        IReadOnlyList<BlockedConnection>? Blocked,
        IReadOnlyList<string> Diagnostics,
        string? Error);

    private void Scan(bool firewall)
    {
        if (_scanning)
        {
            _again = true;
            _againFirewall |= firewall;
            return;
        }

        _scanning = true;
        ScanCount++;
        var request = new ScanRequest(CurrentTime(), RangeSpan, firewall || !_firewallRead, SelectedApp?.AppKey);
        _lastScan = request.Now;
        _background(() =>
        {
            var result = Read(request);
            Post(() => Apply(result));
        });
    }

    /// <summary>Reads everything a scan needs. Runs off the UI thread.</summary>
    private ScanResult Read(ScanRequest request)
    {
        var since = request.Now - request.Span;
        var activity = _session.NetworkActivity;
        var series = new Dictionary<SensorId, HistoryPoint[]>();
        try
        {
            var measures = activity.MeasuresTraffic;
            var apps = activity.GetApps(since);
            var connections = _session.GetConnections();
            var processes = _session.Processes;
            if (measures)
            {
                foreach (var app in apps.Take(MaxSparklines))
                {
                    if (app.AppKey != request.Selected)
                    {
                        FetchSeries(activity, app.AppKey, request.Now - SparkWindow, request.Now, series);
                    }
                }

                if (request.Selected is { } selected)
                {
                    FetchSeries(activity, selected, since, request.Now, series);
                }
            }

            var log = request.Selected is { } key ? activity.GetConnectionLog(since, key) : null;
            FirewallInfo? info = null;
            IReadOnlyList<FirewallRule>? rules = null;
            IReadOnlyList<BlockedConnection>? blocked = null;
            if (request.Firewall)
            {
                info = _session.GetFirewall();
                rules = info is null ? null : _session.GetFirewallRules();
                blocked = info is { CanListBlocked: true } ? _session.GetBlockedConnections(since) : null;
            }

            // Read here, not on the UI thread: a session may block on it until its platform is up.
            var diagnostics = measures ? [] : _session.Diagnostics;
            return new ScanResult(request, measures, apps, connections, processes, series, log, info, rules, blocked,
                diagnostics, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or Win32Exception or ObjectDisposedException or TimeoutException)
        {
            return new ScanResult(request, MeasuresTraffic, [], null, ProcessSnapshot.Empty, series, null, null, null,
                null, [], ex.Message);
        }
    }

    private void FetchSeries(INetworkActivity activity, string appKey, DateTimeOffset oldest, DateTimeOffset newest,
        Dictionary<SensorId, HistoryPoint[]> series)
    {
        series[TrafficSeries.SensorFor(appKey, TrafficDirection.Receive)] =
            Traffic.Fetch(activity, appKey, TrafficDirection.Receive, oldest, newest);
        series[TrafficSeries.SensorFor(appKey, TrafficDirection.Send)] =
            Traffic.Fetch(activity, appKey, TrafficDirection.Send, oldest, newest);
    }

    private void Apply(ScanResult result)
    {
        _scanning = false;
        IsLoading = false;
        if (result.Error is { } error)
        {
            // A failed scan keeps what the page shows; the next interval tries again.
            ErrorText = "Could not read the network activity: " + error;
        }
        else
        {
            ErrorText = null;
            ApplyScan(result);
        }

        if (_again)
        {
            var firewall = _againFirewall;
            _again = false;
            _againFirewall = false;
            Scan(firewall);
        }
    }

    private void ApplyScan(ScanResult result)
    {
        var request = result.Request;
        MeasuresTraffic = result.MeasuresTraffic;

        ListsConnections = result.Connections is not null;
        TrafficNote = TrafficNoteText(result.Diagnostics);
        OnPropertyChanged(nameof(HasTrafficNote));
        OnPropertyChanged(nameof(HasConnectionsNote));
        ScanText = "scanned " + ValueFormatter.FormatClock(request.Now) + " · every " +
            ValueFormatter.FormatInterval(ScanInterval);

        if (request.Firewall)
        {
            _firewallRead = true;
            ApplyFirewall(result, request);
        }

        var processes = ProcessesByPid(result.Processes);
        // Sockets that did not change keep their row (and its resolved host name); the tables then keep their items.
        var previous = new Dictionary<NetworkConnection, ConnectionRowViewModel>(_connectionRows.Count);
        foreach (var row in _connectionRows)
        {
            previous.TryAdd(row.Connection, row);
        }

        var rows = new List<ConnectionRowViewModel>(result.Connections?.Count ?? 0);
        foreach (var connection in result.Connections ?? [])
        {
            var (key, name) = AppOf(connection.ProcessId, processes);
            if (!previous.Remove(connection, out var row) || row.AppKey != key)
            {
                row = new ConnectionRowViewModel(connection, key, name, _formatter);
                row.ResolveHost(_names);
            }

            rows.Add(row);
        }

        if (!Lists.SameItems(rows, _connectionRows))
        {
            _connectionRows = rows;
            Connections.Set(rows);
        }

        Traffic.Set(result.Series);
        Now = request.Now;
        UpdateApps(result, processes);
        if (request.Selected is { } selected && SelectedApp?.AppKey == selected)
        {
            ShowLog(result.SelectedLog ?? [], request.Now);
        }
    }

    private void ApplyFirewall(ScanResult result, ScanRequest request)
    {
        var processes = ProcessesByPid(result.Processes);
        IReadOnlyList<BlockedRowViewModel>? blocked = null;
        if (result.Blocked is { } list)
        {
            var rows = new List<BlockedRowViewModel>(list.Count);
            foreach (var item in list)
            {
                var app = item.ProcessId > 0 && processes.TryGetValue(item.ProcessId, out var process) ? process.Name : null;
                var row = new BlockedRowViewModel(item, request.Now, app);
                row.ResolveHost(_names);
                rows.Add(row);
            }

            blocked = rows;
        }

        Firewall.Apply(result.FirewallInfo, result.Rules, blocked, RangeText);
        OnPropertyChanged(nameof(CanChangeFirewall));
        NotifyCommands();
    }

    private void UpdateApps(ScanResult result, Dictionary<int, ProcessInfo> processes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sockets = new Dictionary<string, (int Open, bool Listening, HashSet<string> Remotes)>(StringComparer.Ordinal);
        foreach (var row in _connectionRows)
        {
            ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(sockets,
                row.AppKey, out var exists);
            if (!exists)
            {
                entry = (0, false, new HashSet<string>(StringComparer.Ordinal));
            }

            entry.Open++;
            entry.Listening |= row.IsListening;
            if (row.Connection.Remote is not null)
            {
                entry.Remotes.Add(row.RemoteText);
            }
        }

        foreach (var app in result.Apps)
        {
            if (!seen.Add(app.AppKey))
            {
                continue;
            }

            var row = RowFor(app.AppKey, app.Name);
            row.SetRange(app.ReceivedBytes, app.SentBytes, app.Connections, _formatter);
        }

        foreach (var row in _connectionRows)
        {
            if (seen.Add(row.AppKey))
            {
                // Open now but not (yet) in the activity history: the range values are those of now.
                var app = RowFor(row.AppKey, row.AppName);
                app.SetRange(double.NaN, double.NaN, sockets[row.AppKey].Remotes.Count, _formatter);
            }
        }

        foreach (var key in _appRows.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _appRows.Remove(key);
        }

        var programs = ProgramsByApp(result.Processes);
        var blocked = Firewall.HelmBlockRules.Select(static r => r.Program).OfType<string>().ToList();
        foreach (var row in _appRows.Values)
        {
            var (open, listening, _) = sockets.TryGetValue(row.AppKey, out var s) ? s : (0, false, null!);
            row.SetSockets(open, listening);
            row.Program = programs.TryGetValue(row.AppKey, out var program) ? program
                : Path.IsPathFullyQualified(row.AppKey) ? row.AppKey : null;
            row.IsBlocked = row.Program is { } path && blocked.Exists(b => SameProgram(b, path));
            row.Now = result.Request.Now;
        }

        SetLocations();

        UpdateRates(result.Processes);
        RebuildApps();

        var remotes = result.Apps.Sum(static a => a.Connections);
        AppCountText = _appRows.Count.ToString(CultureInfo.InvariantCulture) +
            (_appRows.Count == 1 ? " app · " : " apps · ") + remotes.ToString(CultureInfo.InvariantCulture) +
            " remote endpoints in the " + RangeText;
        if (SelectedApp is null && Apps.Count > 0)
        {
            // The busiest real application; "System" (sockets without a process) only when it is all there is.
            SelectedApp = Apps.FirstOrDefault(static a => a.CanBlock) ?? Apps[0];
        }
        else
        {
            ShowSelectedConnections();
        }

        NotifyCommands();
    }

    /// <summary>Rows that share a name (two installs of a program) show where each executable lives.</summary>
    private void SetLocations()
    {
        foreach (var same in _appRows.Values.GroupBy(static r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            var rows = same.ToList();
            var labels = rows.Count > 1 ? AppLocations.Labels([.. rows.Select(static r => r.PathToolTip)]) : null;
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].Location = labels?[i];
            }
        }
    }

    private ActivityAppRowViewModel RowFor(string key, string name)
    {
        if (!_appRows.TryGetValue(key, out var row))
        {
            row = new ActivityAppRowViewModel(key, name, Traffic);
            _appRows[key] = row;
        }

        return row;
    }

    /// <summary>Sorts the app rows; the selected row stays selected (same object across scans).</summary>
    private void RebuildApps()
    {
        var rows = _appRows.Values.ToList();
        _appSort.Apply(rows, CompareApps, static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var selected = SelectedApp;
        _rebuilding = true;
        try
        {
            if (!Lists.SameItems(rows, Apps))
            {
                Apps = rows;
            }

            SelectedApp = selected is not null && _appRows.TryGetValue(selected.AppKey, out var same) ? same : null;
        }
        finally
        {
            _rebuilding = false;
        }

        if (!ReferenceEquals(selected, SelectedApp))
        {
            OnSelectedAppChanged(SelectedApp);
        }
    }

    private int CompareApps(ActivityAppRowViewModel a, ActivityAppRowViewModel b, string column) => column switch
    {
        "receive" => _appSort.CompareNumbers(a.ReceiveRate, b.ReceiveRate),
        "send" => _appSort.CompareNumbers(a.SendRate, b.SendRate),
        "remotes" => a.Remotes.CompareTo(b.Remotes),
        "range" => CompareRange(a, b),
        _ => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>Busiest first: bytes in the range, then open sockets and remote endpoints (all a platform may know).</summary>
    private int CompareRange(ActivityAppRowViewModel a, ActivityAppRowViewModel b)
    {
        var order = _appSort.CompareNumbers(a.ReceivedBytes + a.SentBytes, b.ReceivedBytes + b.SentBytes);
        if (order != 0)
        {
            return order;
        }

        order = a.Remotes.CompareTo(b.Remotes);
        return order != 0 ? order : a.OpenSockets.CompareTo(b.OpenSockets);
    }

    /// <summary>Live per-app rates from the latest process list; NaN where per-process traffic is not measured.</summary>
    private void UpdateRates() => UpdateRates(_session.Processes);

    private void UpdateRates(ProcessSnapshot snapshot)
    {
        var sums = new Dictionary<string, (double Receive, double Send)>(StringComparer.Ordinal);
        if ((snapshot.Fields & ProcessFields.Network) != 0)
        {
            foreach (var process in snapshot.Processes)
            {
                if (process.Extended is not { } extended || !snapshot.Has(process, ProcessFields.Network) ||
                    double.IsNaN(extended.NetworkReceiveRate))
                {
                    continue;
                }

                ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(sums,
                    process.GroupKey, out _);
                sum.Receive += extended.NetworkReceiveRate;
                sum.Send += double.IsNaN(extended.NetworkSendRate) ? 0 : extended.NetworkSendRate;
            }
        }

        foreach (var row in _appRows.Values)
        {
            var (receive, send) = sums.TryGetValue(row.AppKey, out var sum) ? sum : (double.NaN, double.NaN);
            row.SetRates(receive, send, _formatter);
        }

        if (_appSort.Current.Key is "receive" or "send")
        {
            RebuildApps();
        }
    }

    private void ShowSelectedConnections()
    {
        if (SelectedApp is not { } app)
        {
            SelectedConnections = [];
            SelectedConnectionsText = "";
            return;
        }

        var all = _connectionRows.Where(r => r.AppKey == app.AppKey).ToList();
        var rows = all.OrderBy(static r => NetworkText.StateRank(r.Connection.State))
            .ThenBy(static r => r.RemoteText, StringComparer.Ordinal)
            .Take(MaxDetailRows)
            .ToList();
        if (!Lists.SameItems(rows, SelectedConnections))
        {
            SelectedConnections = rows;
        }

        SelectedConnectionsText = all.Count.ToString(CultureInfo.InvariantCulture) + " open now" +
            (all.Count > rows.Count ? " · first " + rows.Count.ToString(CultureInfo.InvariantCulture) : "");
    }

    private void ShowLog(IReadOnlyList<ConnectionLogEntry> log, DateTimeOffset now)
    {
        // Rows whose text did not change are kept, so the list is not rebuilt at every scan.
        var previous = new Dictionary<(string, TransportProtocol, string, int), ConnectionLogRowViewModel>();
        foreach (var row in SelectedLog)
        {
            previous.TryAdd(LogKey(row.Entry), row);
        }

        var rows = new List<ConnectionLogRowViewModel>(Math.Min(log.Count, MaxDetailRows));
        foreach (var entry in log.Take(MaxDetailRows))
        {
            var row = new ConnectionLogRowViewModel(entry, now);
            if (previous.TryGetValue(LogKey(entry), out var old) && old.IsOpen == row.IsOpen &&
                old.LastSeenText == row.LastSeenText && old.FirstSeenText == row.FirstSeenText)
            {
                row = old;
            }
            else
            {
                row.ResolveHost(_names);
            }

            rows.Add(row);
        }

        if (!Lists.SameItems(rows, SelectedLog))
        {
            SelectedLog = rows;
        }

        SelectedLogText = log.Count.ToString(CultureInfo.InvariantCulture) +
            (log.Count == 1 ? " endpoint in the " : " endpoints in the ") + RangeText +
            (log.Count > rows.Count ? " · newest " + rows.Count.ToString(CultureInfo.InvariantCulture) : "");
    }

    private static (string, TransportProtocol, string, int) LogKey(ConnectionLogEntry entry) =>
        (entry.AppKey, entry.Protocol, entry.RemoteAddress, entry.RemotePort);

    /// <summary>The selected app changed: its log and range traffic are read at once (off the UI thread).</summary>
    private void LoadDetail(string appKey)
    {
        var generation = ++_detailGeneration;
        var now = Now == default ? CurrentTime() : Now;
        var since = now - RangeSpan;
        _background(() =>
        {
            IReadOnlyList<ConnectionLogEntry> log;
            var series = new Dictionary<SensorId, HistoryPoint[]>();
            try
            {
                var activity = _session.NetworkActivity;
                log = activity.GetConnectionLog(since, appKey);
                if (activity.MeasuresTraffic)
                {
                    FetchSeries(activity, appKey, since, now, series);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                or Win32Exception or ObjectDisposedException or TimeoutException)
            {
                // The next scan reads it again; the detail stays empty until then.
                return;
            }

            Post(() =>
            {
                if (generation != _detailGeneration || SelectedApp?.AppKey != appKey)
                {
                    return;
                }

                Traffic.Merge(series);
                ShowLog(log, now);
                // The graphs reload when their right edge moves; nudge it so they pick up the new series.
                Now = now == Now ? now.AddTicks(1) : now;
            });
        });
    }

    private void UpdateHosts()
    {
        foreach (var row in _connectionRows)
        {
            row.ResolveHost(_names);
        }

        foreach (var row in SelectedLog)
        {
            row.ResolveHost(_names);
        }

        foreach (var row in Firewall.Blocked)
        {
            row.ResolveHost(_names);
        }

        Connections.HostsChanged();
    }

    private void OnSample()
    {
        if (_active && CurrentTime() - _lastScan >= ScanInterval)
        {
            Scan(firewall: View == ActivityView.Firewall);
        }
    }

    private void OnSettingsChanged()
    {
        var settings = _session.Settings;
        IsRecordingOff = !settings.Collection.NetworkActivity;
        OnPropertyChanged(nameof(ScanInterval));
        _display = settings.Display;
        _formatter = ValueFormatter.From(_display);
        Palette = new MetricPalette(_display);
        Axis = CreateAxis();
        OnPropertyChanged(nameof(MaxRangeLabel));
        if (_active)
        {
            Scan(firewall: false);
        }
    }

    private TimeAxis CreateAxis() =>
        new(RangeSpan, TimeAxis.KneeOf(_display), IsLogarithmic ? TimeAxisMode.Logarithmic : TimeAxisMode.Linear);

    /// <summary>The longest history tier's reach (24 h at the default tiers).</summary>
    private TimeSpan HistoryReach()
    {
        var reach = TimeSpan.Zero;
        foreach (var tier in Traffic.Tiers)
        {
            reach = tier.Span > reach ? tier.Span : reach;
        }

        return reach > TimeSpan.Zero ? reach : TimeSpan.FromHours(24);
    }

    /// <summary>The session's clock: the latest sample (so tests with a manual clock control scans).</summary>
    private DateTimeOffset CurrentTime() =>
        _session.Latest is { Sequence: > 0 } latest ? latest.Time : DateTimeOffset.UtcNow;

    /// <summary>
    /// Why per-app traffic is a dash: the session's own diagnostic about it when there is one, else what the platform
    /// needs.
    /// </summary>
    private string TrafficNoteText(IReadOnlyList<string> diagnostics)
    {
        var why = ProcessColumns.TrafficUnavailableText(_session.PlatformName, diagnostics);
        return diagnostics.Contains(why) ? why : why + " Applications and their connections are still listed.";
    }

    private string FirewallName() => Firewall.Name.Length > 0 ? Firewall.Name : "The firewall";

    private void NotifyCommands()
    {
        RequestBlockCommand.NotifyCanExecuteChanged();
        RequestBlockSelectedCommand.NotifyCanExecuteChanged();
        RequestUnblockSelectedCommand.NotifyCanExecuteChanged();
    }

    private static Dictionary<int, ProcessInfo> ProcessesByPid(ProcessSnapshot snapshot)
    {
        var map = new Dictionary<int, ProcessInfo>(snapshot.Processes.Count);
        foreach (var process in snapshot.Processes)
        {
            map.TryAdd(process.ProcessId, process);
        }

        return map;
    }

    private static Dictionary<string, string> ProgramsByApp(ProcessSnapshot snapshot)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var process in snapshot.Processes)
        {
            if (process.ExecutablePath is { Length: > 0 } path)
            {
                map.TryAdd(process.GroupKey, path);
            }
        }

        return map;
    }

    /// <summary>The application of a socket's process: its group, "system" without a process, "PID n" when unknown.</summary>
    private static (string Key, string Name) AppOf(int processId, Dictionary<int, ProcessInfo> processes) =>
        processId == 0 ? ("system", "System")
        : processes.TryGetValue(processId, out var process) ? (process.GroupKey, process.Name)
        : ("pid/" + processId.ToString(CultureInfo.InvariantCulture),
            "PID " + processId.ToString(CultureInfo.InvariantCulture));

    private static string AppNameOf(string program)
    {
        var name = Path.GetFileName(program);
        return name.Length > 0 ? name : program;
    }

    /// <summary>Program paths compare case-insensitively where file systems usually are (Windows, macOS).</summary>
    private static bool SameProgram(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b,
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private void Post(Action action)
    {
        if (_post is not null)
        {
            _post(action);
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SetActive(false);
            _names.Resolved -= _hosts.Request;
            _session.SettingsChanged -= _settings.Request;
        }

        base.Dispose(disposing);
    }
}

/// <summary>The network activity settings as the page uses them.</summary>
internal static class ActivitySettings
{
    /// <summary>How often the collector lists connections while a window is open (the setting when shorter).</summary>
    public static readonly TimeSpan InteractiveScan = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the page reads again while shown: as often as the collector records while a window is open (every
    /// 2 s, or the setting's interval when shorter), but not more than once a second.
    /// </summary>
    public static TimeSpan ScanInterval(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var interval = TimeSpan.FromMilliseconds(Math.Max(1, settings.Collection.NetworkActivityIntervalMilliseconds));
        return TimeSpan.FromMilliseconds(Math.Max(1000, Math.Min(interval.TotalMilliseconds, InteractiveScan.TotalMilliseconds)));
    }
}
