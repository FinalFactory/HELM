using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Services;
using Helm.Ipc.CollectorService;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// Manages the background <c>helm-collector</c> autostart ("From login") and system service ("Always on") right from
/// Settings → Collection: live status, outdated-binary detection, and Install / Update / Start / Stop / Uninstall
/// actions run off the UI thread.
/// </summary>
public sealed partial class CollectorServicePanelViewModel : ObservableObject
{
    private readonly IHelmSession _session;
    private readonly ICollectorServiceManager _manager;
    private readonly Func<RunMode> _selectedRunMode;
    private readonly Action<RunMode> _applyRunMode;
    private readonly AppRestart _appRestart;
    private readonly Action<Action> _post;
    private readonly Action<Action> _background;
    private readonly Action<string?, CollectorInstallScope?, bool>? _reconnectSession;
    private bool _disposed;

    public CollectorServicePanelViewModel(
        IHelmSession session,
        ICollectorServiceManager manager,
        Func<RunMode> selectedRunMode,
        Action<RunMode> applyRunMode,
        AppRestart appRestart,
        Action<Action>? post = null,
        Action<Action>? background = null,
        Action<string?, CollectorInstallScope?, bool>? reconnectSession = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(selectedRunMode);
        ArgumentNullException.ThrowIfNull(applyRunMode);
        ArgumentNullException.ThrowIfNull(appRestart);
        _session = session;
        _manager = manager;
        _selectedRunMode = selectedRunMode;
        _applyRunMode = applyRunMode;
        _appRestart = appRestart;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));
        _background = background ?? (action => Task.Run(action));
        _reconnectSession = reconnectSession;
        AcceptChanges = true;
        Refresh();
    }

    /// <summary>Current status of the per-user login autostart.</summary>
    public CollectorInstallStatus SessionStatus { get; private set; } =
        new(CollectorInstallScope.Session, false, false, false, true, null, "Checking…");

    /// <summary>Current status of the machine-wide system service.</summary>
    public CollectorInstallStatus SystemStatus { get; private set; } =
        new(CollectorInstallScope.System, false, false, false, false, null, "Checking…");

    /// <summary>Scope currently targeted by the action buttons (null when WithUi and nothing is installed).</summary>
    public CollectorInstallScope? ActiveScope { get; private set; }

    /// <summary>Raised after a service action completes so status bar / About views can refresh outdated badges.</summary>
    public event Action? StatusChanged;

    [ObservableProperty]
    public partial string Heading { get; private set; } = "BACKGROUND COLLECTOR";

    [ObservableProperty]
    public partial string StatusBadge { get; private set; } = "IN-PROCESS";

    [ObservableProperty]
    public partial bool IsBadgeAccent { get; private set; }

    [ObservableProperty]
    public partial bool IsBadgeWarn { get; private set; }

    [ObservableProperty]
    public partial string Detail { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstalledPath))]
    public partial string? InstalledPath { get; private set; }

    public bool HasInstalledPath => !string.IsNullOrWhiteSpace(InstalledPath);

    /// <summary>For installing the system service: whether clients may change settings and act on processes.</summary>
    [ObservableProperty]
    public partial bool AcceptChanges { get; set; }

    [ObservableProperty]
    public partial bool ShowAcceptChangesOption { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    public partial bool IsBusy { get; private set; }

    public bool CanAct => !IsBusy;

    [ObservableProperty]
    public partial bool ShowInstall { get; private set; }

    [ObservableProperty]
    public partial string InstallText { get; private set; } = "Install service";

    [ObservableProperty]
    public partial bool ShowUpdate { get; private set; }

    [ObservableProperty]
    public partial string UpdateText { get; private set; } = "Update service";

    [ObservableProperty]
    public partial bool ShowStart { get; private set; }

    [ObservableProperty]
    public partial bool ShowConnect { get; private set; }

    [ObservableProperty]
    public partial bool ShowStop { get; private set; }

    [ObservableProperty]
    public partial bool ShowUninstall { get; private set; }

    [ObservableProperty]
    public partial bool ShowRestartHelm { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionMessage))]
    public partial string? ActionMessage { get; private set; }

    public bool HasActionMessage => !string.IsNullOrWhiteSpace(ActionMessage);

    [ObservableProperty]
    public partial bool ActionFailed { get; private set; }

    /// <summary>Re-reads status of both scopes and updates presentation for the selected run mode.</summary>
    public void Refresh()
    {
        if (IsBusy)
        {
            return;
        }

        SessionStatus = _manager.GetStatus(CollectorInstallScope.Session);
        SystemStatus = _manager.GetStatus(CollectorInstallScope.System);
        SyncPresentation();
    }

    /// <summary>Updates heading, badge, and visible actions when the Run Mode choice changes (no I/O).</summary>
    public void SyncPresentation()
    {
        var mode = _selectedRunMode();
        if (mode == RunMode.WithUi)
        {
            Heading = "BACKGROUND COLLECTOR";
            ShowAcceptChangesOption = false;
            var installed = SystemStatus.IsInstalled ? SystemStatus : SessionStatus.IsInstalled ? SessionStatus : null;
            if (installed is null)
            {
                ActiveScope = null;
                StatusBadge = "IN-PROCESS";
                IsBadgeAccent = false;
                IsBadgeWarn = false;
                Detail = "HELM samples in-process while the window is open. Choose 'From login' or 'Always on' above to install a background collector.";
                InstalledPath = null;
                ShowInstall = false;
                ShowUpdate = false;
                ShowStart = false;
                ShowConnect = false;
                ShowStop = false;
                ShowUninstall = false;
                return;
            }

            ActiveScope = installed.Scope;
            var kind = installed.Scope == CollectorInstallScope.System ? "system service" : "login autostart";
            StatusBadge = installed.IsRunning ? "INSTALLED · RUNNING" : "INSTALLED · STOPPED";
            IsBadgeAccent = false;
            IsBadgeWarn = installed.IsRunning;
            Detail = $"A {kind} is currently installed. While it runs, HELM still connects to it; uninstall it below to stay purely in-process.";
            InstalledPath = installed.InstalledPath;
            ShowInstall = false;
            ShowUpdate = installed.IsOutdated && installed.CanManage && _manager.BundledExecutable is not null;
            UpdateText = installed.Scope == CollectorInstallScope.System ? "Update service" : "Update autostart";
            ShowStart = false;
            ShowConnect = installed.IsRunning && !IsConnectedTo(_session.Collector, installed.Scope) && _reconnectSession is not null;
            ShowStop = installed.IsRunning && installed.CanManage;
            ShowUninstall = installed.CanManage;
            return;
        }

        var scope = mode == RunMode.AlwaysOn ? CollectorInstallScope.System : CollectorInstallScope.Session;
        var status = scope == CollectorInstallScope.System ? SystemStatus : SessionStatus;
        ActiveScope = scope;
        Heading = scope == CollectorInstallScope.System ? "SYSTEM SERVICE" : "LOGIN AUTOSTART";
        Detail = status.Detail;
        InstalledPath = status.InstalledPath;
        ShowAcceptChangesOption = scope == CollectorInstallScope.System && !status.IsInstalled && status.CanManage;

        if (!status.IsInstalled)
        {
            StatusBadge = "NOT INSTALLED";
            IsBadgeAccent = false;
            IsBadgeWarn = true;
            ShowInstall = status.CanManage;
            InstallText = scope == CollectorInstallScope.System ? "Install service" : "Install autostart";
            ShowUpdate = false;
            ShowStart = false;
            ShowConnect = false;
            ShowStop = false;
            ShowUninstall = false;
            return;
        }

        if (status.IsOutdated)
        {
            StatusBadge = "UPDATE AVAILABLE";
            IsBadgeAccent = false;
            IsBadgeWarn = true;
        }
        else if (status.IsRunning)
        {
            StatusBadge = "RUNNING";
            IsBadgeAccent = true;
            IsBadgeWarn = false;
        }
        else
        {
            StatusBadge = "STOPPED";
            IsBadgeAccent = false;
            IsBadgeWarn = true;
        }

        ShowInstall = false;
        ShowUpdate = status.IsOutdated && status.CanManage && _manager.BundledExecutable is not null;
        UpdateText = scope == CollectorInstallScope.System ? "Update service" : "Update autostart";
        ShowStart = !status.IsRunning && status.CanManage;
        ShowConnect = status.IsRunning && !IsConnectedTo(_session.Collector, scope) && _reconnectSession is not null;
        ShowStop = status.IsRunning && status.CanManage;
        ShowUninstall = status.CanManage;
    }

    [RelayCommand]
    private void Install() => ExecuteAction(CollectorServiceAction.Install);

    [RelayCommand]
    private void Update() => ExecuteAction(CollectorServiceAction.Update);

    [RelayCommand]
    private void Start() => ExecuteAction(CollectorServiceAction.Start);

    [RelayCommand]
    private void Connect()
    {
        if (IsBusy || ActiveScope is not { } scope || _reconnectSession is null)
        {
            return;
        }

        ActionFailed = false;
        ShowRestartHelm = false;
        var noun = scope == CollectorInstallScope.System ? "system service" : "login autostart";
        ActionMessage = $"Connecting to {noun}…";
        _reconnectSession($"Connected to {noun}.", scope, true);
    }

    [RelayCommand]
    private void Stop() => ExecuteAction(CollectorServiceAction.Stop);

    [RelayCommand]
    private void Uninstall() => ExecuteAction(CollectorServiceAction.Uninstall);

    [RelayCommand]
    private void RefreshStatus()
    {
        ActionMessage = null;
        ActionFailed = false;
        Refresh();
    }

    [RelayCommand]
    private void RestartHelm() => _appRestart.Restart();

    internal void ShowStatusMessage(string message)
    {
        ActionFailed = false;
        ActionMessage = message;
        ShowRestartHelm = false;
    }

    internal void MarkDisposed() => _disposed = true;

    private void ExecuteAction(CollectorServiceAction action)
    {
        if (IsBusy || ActiveScope is not { } scope)
        {
            return;
        }

        var acceptChanges = AcceptChanges;
        var wasConnectedToScope = IsConnectedTo(_session.Collector, scope);
        IsBusy = true;
        ActionFailed = false;
        ShowRestartHelm = false;
        ActionMessage = ProgressText(scope, action);

        _background(() =>
        {
            var result = _manager.Run(scope, action, acceptChanges);
            var sessionStatus = _manager.GetStatus(CollectorInstallScope.Session);
            var systemStatus = _manager.GetStatus(CollectorInstallScope.System);
            _post(() =>
            {
                if (_disposed)
                {
                    return;
                }

                IsBusy = false;
                SessionStatus = sessionStatus;
                SystemStatus = systemStatus;
                ActionFailed = !result.Succeeded && !result.Cancelled;
                StatusChanged?.Invoke();

                if (result.Succeeded && action == CollectorServiceAction.Install)
                {
                    var targetMode = scope == CollectorInstallScope.System ? RunMode.AlwaysOn : RunMode.WithSession;
                    _applyRunMode(targetMode);
                }

                var targetStatus = scope == CollectorInstallScope.System ? systemStatus : sessionStatus;
                var isConnectedToScope = IsConnectedTo(_session.Collector, scope);
                var isDisconnectedRemote = _session.Collector.Kind == CollectorKind.Remote &&
                    string.Equals(_session.Collector.Description, "disconnected", StringComparison.OrdinalIgnoreCase);

                var shouldConnectToService = result.Succeeded &&
                    targetStatus.IsRunning &&
                    action is CollectorServiceAction.Install or CollectorServiceAction.Start or CollectorServiceAction.Update &&
                    !isConnectedToScope;

                var shouldDisconnectFromService = result.Succeeded &&
                    action is CollectorServiceAction.Stop or CollectorServiceAction.Uninstall &&
                    (wasConnectedToScope || isConnectedToScope || isDisconnectedRemote);

                if (shouldConnectToService && _reconnectSession is not null)
                {
                    ActionMessage = result.Message + " Connecting…";
                    SyncPresentation();
                    _reconnectSession(result.Message, scope, true);
                    return;
                }

                if (shouldDisconnectFromService && _reconnectSession is not null)
                {
                    ActionMessage = result.Message + " Switching session…";
                    SyncPresentation();
                    _reconnectSession(result.Message, scope, false);
                    return;
                }

                var needsFallbackRestart = shouldConnectToService && _appRestart.IsAvailable;
                ShowRestartHelm = needsFallbackRestart;
                ActionMessage = needsFallbackRestart
                    ? result.Message + " Restart HELM to connect to it."
                    : result.Message;
                SyncPresentation();
            });
        });
    }

    private static bool IsConnectedTo(CollectorInfo collector, CollectorInstallScope scope)
    {
        if (collector.Kind != CollectorKind.Remote)
        {
            return false;
        }

        var prefix = scope == CollectorInstallScope.System ? "service" : "session";
        return collector.Description.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string ProgressText(CollectorInstallScope scope, CollectorServiceAction action)
    {
        var noun = scope == CollectorInstallScope.System ? "system service" : "login autostart";
        var prompt = scope == CollectorInstallScope.System ? " (confirm administrator prompt if asked)" : "";
        return action switch
        {
            CollectorServiceAction.Install => $"Installing {noun}…{prompt}",
            CollectorServiceAction.Update => $"Updating {noun}…{prompt}",
            CollectorServiceAction.Uninstall => $"Removing {noun}…{prompt}",
            CollectorServiceAction.Start => $"Starting {noun}…{prompt}",
            CollectorServiceAction.Stop => $"Stopping {noun}…{prompt}",
            _ => "Working…",
        };
    }

    /// <summary>Safe stand-in used when running with <c>--demo</c> so demo sessions never alter host services.</summary>
    internal sealed class DemoServiceManager : ICollectorServiceManager
    {
        public string? BundledExecutable => null;

        public CollectorInstallStatus GetStatus(CollectorInstallScope scope) => new(
            scope, IsInstalled: false, IsRunning: false, IsOutdated: false, AcceptsChanges: true, InstalledPath: null,
            Detail: "Demo mode: background service management is disabled.", CanManage: false);

        public CollectorActionResult Run(CollectorInstallScope scope, CollectorServiceAction action, bool acceptChanges = true) =>
            new(false, "Background service management is disabled in demo mode.");
    }
}
