using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Services;
using Helm.App.Updates;
using Helm.App.ViewModels.Alerts;
using Helm.App.ViewModels.Incidents;
using Helm.App.ViewModels.Pages;
using Helm.App.ViewModels.Palette;
using Helm.App.ViewModels.Settings;
using Helm.Core.Sensors;
using Helm.Ipc.CollectorService;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels;

/// <summary>An entry of the navigation rail.</summary>
public sealed partial class NavItemViewModel(string key, string title, Action<string> navigate) : ObservableObject
{
    public string Key { get; } = key;

    public string Title { get; } = title;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => navigate(Key);
}

/// <summary>A titled group of the navigation rail (Monitor, System, Analyze).</summary>
public sealed class NavGroupViewModel(string title, IReadOnlyList<NavItemViewModel> items)
{
    /// <summary>Upper-case micro label.</summary>
    public string Title { get; } = title.ToUpperInvariant();

    public IReadOnlyList<NavItemViewModel> Items { get; } = items;
}

/// <summary>
/// The window shell: title bar facts, "That was slow just now" and the command palette, navigation rail, current page,
/// status bar with the alerts indicator, the alert and incident toasts, and the display settings that apply to the
/// whole window (accent, density). Session events arrive on a background thread and are coalesced onto the UI thread.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Start of the collector note when a collector answered but failed the identity check (another user's socket).
    /// </summary>
    public const string UntrustedCollectorNote = "untrusted collector refused";

    /// <summary>Slack on top of three sampling intervals before samples count as stalled.</summary>
    private static readonly TimeSpan StallMargin = TimeSpan.FromSeconds(2);

    private readonly IHelmSession _session;
    private readonly Action<Action>? _post;
    private readonly Action<Action>? _background;
    private readonly AppRestart _restart;
    private readonly Dictionary<string, PageViewModel> _pages = [];
    private readonly UiCoalescer _status;
    private readonly UiCoalescer _display;
    private readonly string? _collectorNote;
    private readonly TimeProvider _time;
    private readonly ITimer _staleCheck;
    private readonly IAppUpdater _updater;
    private readonly ICollectorServiceManager _serviceManager;
    private readonly Action<string?, CollectorInstallScope?, bool>? _reconnectSession;
    private CancellationTokenSource? _updateCheckCts;
    private UpdateCheckResult? _startupUpdateResult;
    private PageViewModel? _activePage;
    private bool _windowVisible = true;
    private long _visibleSince;
    private long _lastSequence = -1;
    private long _lastFresh;

    /// <param name="session">The data source.</param>
    /// <param name="post">Queues work on the UI thread; null uses the Avalonia dispatcher (tests pass their own).</param>
    /// <param name="restart">Restarts the app; null restarts the current process through the Avalonia lifetime.</param>
    /// <param name="schedule">Runs an action once after a delay (toasts); null uses a dispatcher timer.</param>
    /// <param name="collectorNote">
    /// Why the app samples in-process although the settings asked for a collector ("service not running"), shown
    /// with the collector in the status bar while <see cref="CollectorInfo.Kind"/> is <see cref="CollectorKind.InProcess"/>.
    /// </param>
    /// <param name="background">
    /// Runs slow session calls off the UI thread (system lists, "that was slow"); null uses the thread pool, tests run
    /// them inline.
    /// </param>
    /// <param name="time">
    /// Clock for how long no new sample arrived (a stalled session stops being "live"); null uses the system clock.
    /// </param>
    public MainViewModel(IHelmSession session, Action<Action>? post = null, AppRestart? restart = null,
        Func<TimeSpan, Action, IDisposable>? schedule = null, string? collectorNote = null,
        Action<Action>? background = null, TimeProvider? time = null, IAppUpdater? updater = null,
        Action<string?, CollectorInstallScope?, bool>? reconnectSession = null,
        ICollectorServiceManager? serviceManager = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _time = time ?? TimeProvider.System;
        _collectorNote = string.IsNullOrWhiteSpace(collectorNote) ? null : collectorNote.Trim();
        _post = post;
        _background = background;
        _restart = restart ?? AppRestart.ForCurrentProcess();
        _updater = updater ?? new AppUpdater();
        _serviceManager = serviceManager ?? (session.Collector.Kind == CollectorKind.Demo
            ? new CollectorServicePanelViewModel.DemoServiceManager()
            : new CollectorServiceManager());
        _reconnectSession = reconnectSession;

        NavItemViewModel Item(string key, string title) => new(key, title, Navigate);
        Groups =
        [
            new NavGroupViewModel("Monitor",
            [
                Item("overview", "Overview"), Item("processes", "Processes"), Item("performance", "Performance"),
                Item("network", "Network"), Item("storage", "Storage"),
            ]),
            new NavGroupViewModel("System",
                [Item("services", "Services"), Item("startup", "Startup"), Item("users", "Users"), Item("hardware", "Hardware")]),
            new NavGroupViewModel("Analyze",
                [
                    Item("history", "History"), Item("incidents", "Incidents"), Item("power", "Power"),
                    Item("activity", "Network activity"),
                ]),
        ];
        SettingsItem = Item("settings", "Settings");

        Alerts = new AlertCenterViewModel(session, post, schedule);
        Incidents = new IncidentCenterViewModel(session, ShowIncident, post, schedule, background);
        Palette = new CommandPaletteViewModel(session, CreateCommands(), ShowProcess);
        _status = new UiCoalescer(UpdateStatus, post);
        _display = new UiCoalescer(UpdateDisplay, post);
        session.SampleArrived += _status.Request;
        session.ProcessesUpdated += _status.Request;
        session.SettingsChanged += _status.Request;
        session.SettingsChanged += _display.Request;
        // Samples stop arriving when the collector is gone or stalls: a timer re-checks the age of the latest one.
        _staleCheck = _time.CreateTimer(static state => ((UiCoalescer)state!).Request(), _status,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        session.ConnectionChanged += OnConnectionChanged;

        Navigate("overview");
        UpdateStatus();
        UpdateDisplay();
        StartOptionalUpdateCheck();
        StartCollectorOutdatedCheck();
    }

    public IReadOnlyList<NavGroupViewModel> Groups { get; }

    public NavItemViewModel SettingsItem { get; }

    /// <summary>Host name for the title bar; a dash until the session is ready (reading it earlier would block).</summary>
    [ObservableProperty]
    public partial string HostName { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>The title-bar search: pages, processes and actions.</summary>
    public CommandPaletteViewModel Palette { get; }

    /// <summary>Status bar indicator, flyout and toast of alerts.</summary>
    public AlertCenterViewModel Alerts { get; }

    /// <summary>"That was slow just now" and the toast when an incident is recorded.</summary>
    public IncidentCenterViewModel Incidents { get; }

    [ObservableProperty]
    public partial PageViewModel? CurrentPage { get; private set; }

    [ObservableProperty]
    public partial string Uptime { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>
    /// "live · 1 s" while fresh samples arrive; "waiting · 1 s" before the first; "disconnected · reconnecting" while
    /// the collector connection is lost; "no new samples · 1 s" when samples stopped arriving.
    /// </summary>
    [ObservableProperty]
    public partial string SamplingState { get; private set; } = "";

    /// <summary>Fresh samples arrive from a connected collector.</summary>
    [ObservableProperty]
    public partial bool IsLive { get; private set; }

    /// <summary>The collector is disconnected or samples stopped arriving: the sampling state takes the warning colour.</summary>
    [ObservableProperty]
    public partial bool HasSamplingProblem { get; private set; }

    [ObservableProperty]
    public partial string SourcesText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateAvailable), nameof(UpdateIndicatorText))]
    public partial string? UpdateAvailableTag { get; private set; }

    public bool HasUpdateAvailable => !string.IsNullOrWhiteSpace(UpdateAvailableTag);

    public string UpdateIndicatorText => UpdateAvailableTag is null ? "" : "update " + UpdateAvailableTag;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollectorUpdate), nameof(CollectorUpdateText))]
    public partial CollectorInstallScope? OutdatedCollectorScope { get; private set; }

    public bool HasCollectorUpdate => OutdatedCollectorScope is not null;

    public string CollectorUpdateText => OutdatedCollectorScope switch
    {
        CollectorInstallScope.System => "update service",
        CollectorInstallScope.Session => "update autostart",
        _ => "",
    };

    /// <summary>All providers are sampling without errors.</summary>
    [ObservableProperty]
    public partial bool SourcesHealthy { get; private set; }

    [ObservableProperty]
    public partial string ProcessCountText { get; private set; } = "";

    [ObservableProperty]
    public partial string ThreadCountText { get; private set; } = "";

    [ObservableProperty]
    public partial string IntervalText { get; private set; } = "";

    [ObservableProperty]
    public partial string HistoryText { get; private set; } = "";

    [ObservableProperty]
    public partial string CollectorText { get; private set; } = "";

    /// <summary>
    /// Why the app samples in-process although a collector was asked for, in full (the status bar's tooltip); null
    /// when nothing fell back.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollectorNote))]
    public partial string? CollectorTip { get; private set; }

    /// <summary>The collector is not the one the settings asked for: the status bar text carries the warning colour.</summary>
    public bool HasCollectorNote => CollectorTip is not null;

    /// <summary>The accent colour from the display settings (selection, focus, "now").</summary>
    [ObservableProperty]
    public partial Color Accent { get; private set; } = MetricPalette.DefaultAccent;

    /// <summary>Display density is compact: lists use shorter rows.</summary>
    [ObservableProperty]
    public partial bool IsCompact { get; private set; }

    /// <summary>Switches the content area to a page; unknown keys are ignored.</summary>
    [RelayCommand]
    public void Navigate(string key)
    {
        var item = AllItems().FirstOrDefault(i => i.Key == key);
        if (item is null)
        {
            return;
        }

        foreach (var other in AllItems())
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        if (!_pages.TryGetValue(key, out var page))
        {
            // Settings restarts the app ("Restart and apply") through the shell's restart service.
            if (key == "settings")
            {
                var settingsPage = new SettingsPageViewModel(_session, _post, _restart, serviceManager: _serviceManager,
                    background: _background, updater: _updater, initialUpdateResult: _startupUpdateResult,
                    reconnectSession: _reconnectSession);
                settingsPage.About.Updates.UpdateAvailableChanged += tag => UpdateAvailableTag = tag;
                settingsPage.About.Updates.OutdatedCollectorChanged += scope => OutdatedCollectorScope = scope;
                page = settingsPage;
            }
            else
            {
                page = PageFactory.Create(key, item.Title, _session, _post, _background);
            }
            _pages[key] = page;
            Wire(page);
        }

        if (!ReferenceEquals(_activePage, page))
        {
            _activePage?.SetActive(false);
            _activePage = page;
            page.SetActive(true);
        }

        CurrentPage = page;
        Incidents.SuppressToasts = page is IncidentsPageViewModel;
    }

    /// <summary>Opens the Incidents page on an incident (a graph marker, the toast).</summary>
    public void ShowIncident(Guid id)
    {
        Navigate("incidents");
        if (CurrentPage is IncidentsPageViewModel incidents)
        {
            incidents.Select(id);
        }
    }

    /// <summary>Opens the History page with a moment pinned (an incident's "Show in History").</summary>
    public void ShowMoment(DateTimeOffset moment)
    {
        Navigate("history");
        if (CurrentPage is HistoryPageViewModel history)
        {
            history.ShowMoment(moment);
        }
    }

    /// <summary>
    /// The window was minimized or restored: the collector samples fast only while a window is visible
    /// (<see cref="IHelmSession.SetInteractive"/>).
    /// </summary>
    public void SetWindowVisible(bool visible)
    {
        if (visible && !_windowVisible)
        {
            // The first fast sample after a restore gets the full grace period before "no new samples".
            _visibleSince = _time.GetTimestamp();
        }

        _windowVisible = visible;
        _session.SetInteractive(visible);
        _status.Request();
    }

    /// <summary>Opens the Processes page on a process (from the palette).</summary>
    public void ShowProcess(int processId)
    {
        Navigate("processes");
        if (CurrentPage is ProcessesPageViewModel processes)
        {
            processes.ShowProcess(processId);
        }
    }

    /// <summary>Opens Network activity on one of its views (from the palette).</summary>
    public void ShowActivity(ActivityView view)
    {
        Navigate("activity");
        if (CurrentPage is ActivityPageViewModel activity)
        {
            activity.Show(view);
        }
    }

    /// <summary>Switches every graph between logarithmic and linear time, following the current page's state.</summary>
    [RelayCommand]
    public void ToggleTimeAxis()
    {
        var modes = _pages.Values.OfType<ITimeAxisMode>().ToList();
        var current = _activePage as ITimeAxisMode ?? modes.FirstOrDefault();
        var logarithmic = !(current?.IsLogarithmic ?? _session.Settings.Display.LogarithmicTimeByDefault);
        foreach (var mode in modes)
        {
            mode.IsLogarithmic = logarithmic;
        }
    }

    [RelayCommand]
    public void SampleNow() => _session.SampleNow();

    [RelayCommand]
    public void OpenSettings() => Navigate("settings");

    /// <summary>Restarts HELM (from the palette).</summary>
    [RelayCommand]
    public void Restart() => _restart.Restart();

    private IEnumerable<NavItemViewModel> AllItems() => Groups.SelectMany(static g => g.Items).Append(SettingsItem);

    private List<PaletteCommand> CreateCommands()
    {
        var commands = new List<PaletteCommand>();
        foreach (var item in AllItems())
        {
            var key = item.Key;
            commands.Add(new PaletteCommand(PaletteItemKind.Page, item.Title, "", "go to page view " + key,
                () => Navigate(key)));
        }

        commands.Add(new PaletteCommand(PaletteItemKind.Action, "That was slow just now",
            "Record the last seconds as an incident, with what stood out", "slow lag hang stall freeze incident mark",
            Incidents.MarkSlowNow));
        commands.Add(new PaletteCommand(PaletteItemKind.Action, "Sample now", "Take a sample at once",
            "snapshot refresh", SampleNow));
        commands.Add(new PaletteCommand(PaletteItemKind.Action, "Toggle time axis log/linear",
            "All graphs at once", "logarithmic linear time axis graphs", ToggleTimeAxis));
        commands.Add(new PaletteCommand(PaletteItemKind.Action, "Show open connections",
            "Every socket open now, with its application", "network sockets ports connections netstat tcp udp",
            () => ShowActivity(ActivityView.Connections)));
        commands.Add(new PaletteCommand(PaletteItemKind.Action, "Show firewall",
            "Firewall state, HELM's block rules and blocked connections", "firewall block rules blocked",
            () => ShowActivity(ActivityView.Firewall)));
        commands.Add(new PaletteCommand(PaletteItemKind.Action, "Open settings", "", "preferences options modules",
            OpenSettings));
        if (_restart.IsAvailable)
        {
            commands.Add(new PaletteCommand(PaletteItemKind.Action, "Restart HELM",
                "Applies settings that need a restart", "restart reload quit", Restart));
        }

        return commands;
    }

    /// <summary>Connects what a page asks of the shell: opening an incident, a process, or a moment in History.</summary>
    private void Wire(PageViewModel page)
    {
        if (page is IOpensIncidents opens)
        {
            opens.IncidentRequested += ShowIncident;
        }

        if (page is OverviewViewModel overview)
        {
            overview.ProcessRequested += ShowProcess;
        }

        if (page is IncidentsPageViewModel incidents)
        {
            incidents.MomentRequested += ShowMoment;
        }
    }

    private void UpdateStatus()
    {
        var settings = _session.Settings;
        var interval = TimeSpan.FromMilliseconds(settings.Collection.FastIntervalMilliseconds);
        var latest = _session.Latest;
        var now = latest.Sequence > 0 ? latest.Time : DateTimeOffset.UtcNow;

        if (_session.IsReady)
        {
            var host = _session.Host;
            HostName = host?.HostName ?? SensorFormatter.NotAvailable;
            Uptime = ValueFormatter.FormatUptime(host?.BootTime, now);
        }
        var connected = _session.IsConnected;
        var stalled = IsStalled(latest.Sequence, interval) && latest.Sequence > 0 && connected;
        IsLive = latest.Sequence > 0 && connected && !stalled;
        HasSamplingProblem = !connected || stalled;
        SamplingState = !connected ? "disconnected · reconnecting"
            : stalled ? "no new samples · " + ValueFormatter.FormatInterval(interval)
            : (IsLive ? "live · " : "waiting · ") + ValueFormatter.FormatInterval(interval);
        IntervalText = "sample " + ValueFormatter.FormatInterval(interval);

        var statuses = _session.GetProviderStatuses();
        var healthy = 0;
        foreach (var status in statuses)
        {
            if (status.State is not (ProviderState.Failing or ProviderState.Faulted))
            {
                healthy++;
            }
        }

        SourcesText = string.Create(CultureInfo.InvariantCulture, $"sources {healthy} / {statuses.Count}");
        // The statuses of a lost or stalled collector are the last it reported: no claim of health now.
        SourcesHealthy = !HasSamplingProblem && statuses.Count > 0 && healthy == statuses.Count;

        var processes = _session.Processes;
        var hasProcesses = processes.Time != DateTimeOffset.MinValue;
        ProcessCountText = (hasProcesses ? ValueFormatter.FormatCount(processes.Processes.Count) : SensorFormatter.NotAvailable) +
            " processes";
        ThreadCountText = (hasProcesses && processes.Fields.HasFlag(Core.Processes.ProcessFields.ThreadCount)
            ? ValueFormatter.FormatCount(processes.ThreadCount)
            : SensorFormatter.NotAvailable) + " threads";

        HistoryText = settings.History.Enabled ? "history " + ValueFormatter.FormatAge(HistorySpan(settings.History))
            : "history off";
        var collector = _session.Collector;
        var fellBack = collector.Kind == CollectorKind.InProcess && _collectorNote is not null;
        CollectorText = ValueFormatter.FormatCollector(collector) + (fellBack ? " · " + ShortNote(_collectorNote!) : "");
        CollectorTip = fellBack ? "Sampling inside the app: " + _collectorNote : null;
    }

    /// <summary>
    /// Whether no new sample arrived for three sampling intervals plus a margin (a busy collector, jitter) while the
    /// window is visible. Measured on the app's own monotonic clock from when a new sequence was seen, so the
    /// collector's clock does not matter. Arms the timer that re-checks when that age is reached, so a stall shows without any
    /// event from the session. Minimized, the collector samples slowly on purpose: nothing counts as stalled.
    /// </summary>
    private bool IsStalled(long sequence, TimeSpan interval)
    {
        if (sequence != _lastSequence)
        {
            _lastSequence = sequence;
            _lastFresh = _time.GetTimestamp();
        }

        if (!_windowVisible)
        {
            _staleCheck.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return false;
        }

        var limit = (interval * 3) + StallMargin;
        var age = _time.GetElapsedTime(Math.Max(_lastFresh, _visibleSince));
        if (age > limit)
        {
            // The next sample (or a reconnect) updates the state; nothing to re-check until then.
            _staleCheck.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return true;
        }

        _staleCheck.Change(limit - age + TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
        return false;
    }

    private void OnConnectionChanged(bool connected) => _status.Request();

    /// <summary>
    /// The note itself when it is short ("service not running"); a refused collector by that name (it matters);
    /// "fallback" otherwise (the tooltip has it all).
    /// </summary>
    private static string ShortNote(string note) =>
        note.StartsWith(UntrustedCollectorNote, StringComparison.Ordinal) ? UntrustedCollectorNote
        : note.Length <= 28 ? note
        : "fallback";

    private void UpdateDisplay()
    {
        var display = _session.Settings.Display;
        Accent = new MetricPalette(display).Accent;
        IsCompact = display.Density == Density.Compact;
    }

    /// <summary>The longest tier's span: how far back the history reaches (24 h at the default tiers).</summary>
    private static TimeSpan HistorySpan(HistorySettings history) => TimeSpan.FromSeconds(Math.Max(
        Math.Max((double)history.Tier0ResolutionSeconds * history.Tier0Buckets,
            (double)history.Tier1ResolutionSeconds * history.Tier1Buckets),
        (double)history.Tier2ResolutionSeconds * history.Tier2Buckets));

    [RelayCommand]
    public void OpenUpdates()
    {
        Navigate("settings");
        if (CurrentPage is SettingsPageViewModel settings)
        {
            settings.SelectSection("about");
        }
    }

    internal void RefreshOutdatedCollector()
    {
        if (_pages.TryGetValue("settings", out var p) && p is SettingsPageViewModel settings)
        {
            settings.CollectorService.Refresh();
            settings.About.Updates.RefreshCollectorStatus();
            return;
        }

        StartCollectorOutdatedCheck();
    }

    private void StartCollectorOutdatedCheck()
    {
        if (_session.Collector.Kind == CollectorKind.Demo || _serviceManager.BundledExecutable is null)
        {
            OutdatedCollectorScope = null;
            return;
        }

        var post = _post ?? (action => Avalonia.Threading.Dispatcher.UIThread.Post(action));
        var run = _background ?? (action => Task.Run(action));
        run(() =>
        {
            CollectorInstallScope? outdated = null;
            var system = _serviceManager.GetStatus(CollectorInstallScope.System);
            if (system.IsInstalled && system.IsOutdated && system.CanManage)
            {
                outdated = CollectorInstallScope.System;
            }
            else
            {
                var session = _serviceManager.GetStatus(CollectorInstallScope.Session);
                if (session.IsInstalled && session.IsOutdated && session.CanManage)
                {
                    outdated = CollectorInstallScope.Session;
                }
            }

            post(() => OutdatedCollectorScope = outdated);
        });
    }

    private void StartOptionalUpdateCheck()
    {
        if (_session.Collector.Kind == CollectorKind.Demo || !_session.Settings.Updates.CheckOnStartup)
        {
            return;
        }

        var includePrereleases = _session.Settings.Updates.IncludePrereleases;
        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        var currentVersion = AboutViewModel.AppVersion();
        var post = _post ?? (action => Avalonia.Threading.Dispatcher.UIThread.Post(action));
        _ = Task.Run(async () =>
        {
            var result = await _updater.CheckAsync(currentVersion, includePrereleases, cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || !result.Succeeded)
            {
                return;
            }

            post(() =>
            {
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                _startupUpdateResult = result;
                if (result.UpdateAvailable && result.Release is not null)
                {
                    UpdateAvailableTag = result.Release.TagName;
                }

                if (_pages.TryGetValue("settings", out var p) && p is SettingsPageViewModel settings)
                {
                    settings.About.Updates.ApplyCheckResult(result);
                }
            });
        }, cts.Token);
    }

    public void Dispose()
    {
        _updateCheckCts?.Cancel();
        _updateCheckCts?.Dispose();
        _staleCheck.Dispose();
        _session.ConnectionChanged -= OnConnectionChanged;

        _session.SampleArrived -= _status.Request;
        _session.ProcessesUpdated -= _status.Request;
        _session.SettingsChanged -= _status.Request;
        _session.SettingsChanged -= _display.Request;
        Alerts.Dispose();
        Incidents.Dispose();
        foreach (var page in _pages.Values)
        {
            page.Dispose();
        }

        _pages.Clear();
    }
}
