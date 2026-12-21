using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.Services;
using Helm.App.Updates;
using Helm.App.ViewModels.Alerts;
using Helm.App.ViewModels.Settings;
using Helm.Ipc.CollectorService;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Pages;

/// <summary>
/// The Settings page: a section list (Modules, Collection, History, Display, Alerts, Diagnosis, About) and the
/// selected section with its Apply bar. Form sections edit one shared draft of the settings; Modules applies through
/// <see cref="IHelmSession.ApplyModules"/>. Changes made elsewhere (the file edited by hand) flow in through
/// <see cref="IHelmSession.SettingsChanged"/> without losing the user's edits.
/// </summary>
public sealed partial class SettingsPageViewModel : PageViewModel
{
    private readonly IHelmSession _session;
    private readonly UiCoalescer _settings;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _alerts;
    private ValueFormatter _formatter;
    private bool _active;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="restart">
    /// Restarts the app ("Restart and apply") when the collector cannot restart on its own
    /// (<see cref="IHelmSession.CanRestartCollector"/>); null restarts the current process.
    /// </param>
    /// <param name="loadNotices">Reads the third-party notices; null reads the file next to the app.</param>
    /// <param name="serviceManager">Queries and manages the background collector service; null uses the OS default (disabled in demo mode).</param>
    /// <param name="background">Runs service install/update/uninstall off the UI thread; null uses <see cref="Task.Run(Action)"/>.</param>
    /// <param name="updater">GitHub Releases updater; null uses the default updater.</param>
    /// <param name="initialUpdateResult">Update check result already obtained at startup, if any.</param>
    /// <param name="reconnectSession">Hot-swaps the window's session in-place without restarting the app.</param>
    public SettingsPageViewModel(IHelmSession session, Action<Action>? post = null, AppRestart? restart = null,
        Func<string>? loadNotices = null, ICollectorServiceManager? serviceManager = null,
        Action<Action>? background = null, IAppUpdater? updater = null,
        UpdateCheckResult? initialUpdateResult = null,
        Action<string?, CollectorInstallScope?, bool>? reconnectSession = null)
        : base("settings", "Settings")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _formatter = ValueFormatter.From(session.Settings.Display);
        var appRestart = restart ?? AppRestart.ForCurrentProcess();
        var target = new RestartTarget(session, appRestart);

        Collection = SettingsForms.Collection();
        History = SettingsForms.History();
        Display = SettingsForms.Display();
        Diagnosis = SettingsForms.Diagnosis();
        Alerts = new AlertsSectionViewModel(SettingsForms.AlertSwitches(),
            new AlertRulesField(() => _session.Latest.Catalog, () => _formatter));
        Draft = new SettingsDraft(session, target,
            [.. Collection.Fields, .. History.Fields, .. Display.Fields, .. Diagnosis.Fields, .. Alerts.Fields]);
        var resolvedServiceManager = serviceManager ?? (session.Collector.Kind == CollectorKind.Demo
            ? new CollectorServicePanelViewModel.DemoServiceManager()
            : new CollectorServiceManager());
        CollectorService = new CollectorServicePanelViewModel(session, resolvedServiceManager,
            () => Draft.Edited.Collection.RunMode, ApplyInstalledRunMode, appRestart, post, background, reconnectSession);
        CollectionSection = new CollectionSectionViewModel(Collection, CollectorService);
        Modules = new ModulesViewModel(session, target);
        About = new AboutViewModel(session, loadNotices, updater, post, initialUpdateResult,
            resolvedServiceManager, background);
        About.Updates.CollectorUpdated += CollectorService.Refresh;
        CollectorService.StatusChanged += About.Updates.RefreshCollectorStatus;

        SettingsSectionViewModel Section(string key, string title, string description, object content,
            PendingChangesViewModel? changes, Func<int> count) =>
            new(key, title, description, content, changes, count, SelectSection);

        Sections =
        [
            Section("modules", "Modules", "What HELM loads. Switching a module off stops its sampling at once.",
                Modules, Modules, () => Modules.ChangeCount),
            Section("collection", "Collection", "How often HELM samples, background service management, and what it keeps.",
                CollectionSection, Draft, () => Collection.ChangeCount),
            Section("history", "History", "The tiered history file behind the time graphs.", History, Draft,
                () => History.ChangeCount),
            Section("display", "Display", "Units, time axis, colours and layout. Applies to all views at once.",
                Display, Draft, () => Display.ChangeCount),
            Section("alerts", "Alerts", "Rules that watch a sensor, and the alerts they raised.", Alerts, Draft,
                () => Alerts.ChangeCount),
            Section("diagnosis", "Diagnosis", "Stall diagnosis: what HELM records to explain \"that was slow\".",
                Diagnosis, Draft, () => Diagnosis.ChangeCount),
            Section("about", "About", "Version, platform and what HELM itself costs.", About, null, static () => 0),
        ];

        Draft.Changed += RefreshCounts;
        Modules.Changed += RefreshCounts;
        SelectSection(Sections[0]);

        _settings = new UiCoalescer(OnSettingsChanged, post);
        _samples = new UiCoalescer(OnSample, post);
        _alerts = new UiCoalescer(RefreshAlerts, post);
        session.SettingsChanged += _settings.Request;
        session.AlertChanged += OnAlertChanged;
        RefreshAlerts();
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    public IReadOnlyList<SettingsSectionViewModel> Sections { get; }

    [ObservableProperty]
    public partial SettingsSectionViewModel SelectedSection { get; private set; } = null!;

    public ModulesViewModel Modules { get; }

    public SettingsDraft Draft { get; }

    public FormSectionViewModel Collection { get; }

    public CollectionSectionViewModel CollectionSection { get; }

    public CollectorServicePanelViewModel CollectorService { get; }

    public FormSectionViewModel History { get; }

    public FormSectionViewModel Display { get; }

    public FormSectionViewModel Diagnosis { get; }

    public AlertsSectionViewModel Alerts { get; }

    public AboutViewModel About { get; }

    public override void SetActive(bool active)
    {
        if (active == _active)
        {
            return;
        }

        _active = active;
        // Samples only matter for About's usage figures, and only while the page is shown.
        if (active)
        {
            _session.SampleArrived += _samples.Request;
        }
        else
        {
            _session.SampleArrived -= _samples.Request;
        }

        if (active)
        {
            // Show what is true now: modules, alerts and usage may have changed while the page was hidden.
            Modules.Refresh();
            RefreshAlerts();
            if (SelectedSection.Content == About)
            {
                About.Refresh();
            }
            else if (SelectedSection.Content == CollectionSection)
            {
                CollectorService.Refresh();
            }
        }
    }

    /// <summary>Shows a section by key ("modules", "display", …); unknown keys are ignored.</summary>
    public void SelectSection(string key)
    {
        if (Sections.FirstOrDefault(s => s.Key == key) is { } section)
        {
            SelectSection(section);
        }
    }

    private void SelectSection(SettingsSectionViewModel section)
    {
        foreach (var other in Sections)
        {
            other.IsSelected = ReferenceEquals(other, section);
        }

        SelectedSection = section;
        if (section.Content == About)
        {
            About.Refresh();
        }
        else if (section.Content == CollectionSection)
        {
            CollectorService.Refresh();
        }
    }

    private void RefreshCounts()
    {
        foreach (var section in Sections)
        {
            section.RefreshChangeCount();
        }

        CollectorService.SyncPresentation();
    }

    private void ApplyInstalledRunMode(RunMode mode)
    {
        if (_session.Settings.Collection.RunMode == mode)
        {
            return;
        }

        var next = _session.Settings;
        next.Collection.RunMode = mode;
        _session.ApplySettings(next);
        Draft.Rebase(_session.Settings);
    }

    private void OnSettingsChanged()
    {
        var settings = _session.Settings;
        _formatter = ValueFormatter.From(settings.Display);
        Draft.Rebase(settings);
        Modules.Refresh();
        RefreshAlerts();
    }

    private void OnSample()
    {
        if (_active && SelectedSection.Content == About)
        {
            var latest = _session.Latest;
            About.RefreshIfDue(latest.Sequence > 0 ? latest.Time : DateTimeOffset.UtcNow);
        }
    }

    private void OnAlertChanged(AlertEvent _) => _alerts.Request();

    private void RefreshAlerts()
    {
        var snapshot = _session.Latest;
        var now = snapshot.Sequence > 0 ? snapshot.Time : DateTimeOffset.UtcNow;
        var rules = _session.Settings.Alerts;
        Alerts.Recent =
        [
            .. _session.Alerts.OrderByDescending(static a => a.IsActive).ThenByDescending(static a => a.Started)
                .Select(a => AlertItemViewModel.Create(a, snapshot.Catalog, _formatter, rules, now)),
        ];
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.SettingsChanged -= _settings.Request;
            if (_active)
            {
                _session.SampleArrived -= _samples.Request;
            }

            _session.AlertChanged -= OnAlertChanged;
            Draft.Changed -= RefreshCounts;
            Modules.Changed -= RefreshCounts;
            About.Updates.CollectorUpdated -= CollectorService.Refresh;
            CollectorService.StatusChanged -= About.Updates.RefreshCollectorStatus;
            CollectorService.MarkDisposed();
            About.Updates.Dispose();
        }

        base.Dispose(disposing);
    }
}
