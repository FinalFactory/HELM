using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.ViewModels.SystemLists;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>One service in the Services table. Immutable; rows are rebuilt on every read.</summary>
public sealed class ServiceRowViewModel
{
    public ServiceRowViewModel(ServiceInfo service)
    {
        ArgumentNullException.ThrowIfNull(service);
        Service = service;
        StateText = StateName(service.State);
        StartModeText = service.StartMode switch
        {
            ServiceStartMode.Automatic => "automatic",
            ServiceStartMode.AutomaticDelayed => "delayed",
            ServiceStartMode.Manual => "manual",
            ServiceStartMode.Disabled => "disabled",
            ServiceStartMode.TriggerStart => "manual (trigger)",
            _ => SensorFormatter.NotAvailable,
        };
        PidText = service.ProcessId is { } pid ? pid.ToString(CultureInfo.InvariantCulture) : SensorFormatter.NotAvailable;
    }

    public ServiceInfo Service { get; }

    public string Name => Service.Name;

    /// <summary>The display name; the key when the OS has none.</summary>
    public string DisplayName => Service.DisplayName.Length > 0 ? Service.DisplayName : Service.Name;

    /// <summary>The key next to the display name, when it differs.</summary>
    public bool ShowsName => !string.Equals(DisplayName, Service.Name, StringComparison.Ordinal);

    /// <summary>"  wuauserv" after the display name in the table; empty when the key is the name.</summary>
    public string NameSuffix => ShowsName ? "  " + Service.Name : "";

    public string Description => Service.Description ?? SensorFormatter.NotAvailable;

    /// <summary>"running", "stopped", "failed", …</summary>
    public string StateText { get; }

    public string StartModeText { get; }

    public string PidText { get; }

    public string AccountText => string.IsNullOrEmpty(Service.Account) ? SensorFormatter.NotAvailable : Service.Account;

    public string PathText =>
        string.IsNullOrEmpty(Service.ExecutablePath) ? SensorFormatter.NotAvailable : Service.ExecutablePath;

    public bool IsRunning => Service.State == ServiceState.Running;

    /// <summary>Stopped (or unknown): the quiet state.</summary>
    public bool IsStopped => Service.State is ServiceState.Stopped or ServiceState.Unknown;

    /// <summary>Between states (starting, stopping, pausing, paused): the warning colour.</summary>
    public bool IsTransient => Service.State is ServiceState.Starting or ServiceState.Stopping or ServiceState.Pausing
        or ServiceState.Paused;

    public bool IsFailed => Service.State == ServiceState.Failed;

    public static string StateName(ServiceState state) => state switch
    {
        ServiceState.Stopped => "stopped",
        ServiceState.Starting => "starting",
        ServiceState.Running => "running",
        ServiceState.Stopping => "stopping",
        ServiceState.Paused => "paused",
        ServiceState.Pausing => "pausing",
        ServiceState.Failed => "failed",
        _ => "unknown",
    };

    /// <summary>Running first, then the states that need attention, then stopped: the order of the STATE column.</summary>
    internal int StateRank => Service.State switch
    {
        ServiceState.Running => 0,
        ServiceState.Failed => 1,
        ServiceState.Starting or ServiceState.Stopping or ServiceState.Pausing or ServiceState.Paused => 2,
        ServiceState.Stopped => 3,
        _ => 4,
    };

    /// <summary>The order of the STARTUP column: automatic, delayed, manual, manual (trigger), disabled, unknown.</summary>
    internal int StartModeRank => Service.StartMode switch
    {
        ServiceStartMode.Automatic => 0,
        ServiceStartMode.AutomaticDelayed => 1,
        ServiceStartMode.Manual => 2,
        ServiceStartMode.TriggerStart => 3,
        ServiceStartMode.Disabled => 4,
        _ => 5,
    };
}

/// <summary>A start or stop waiting for confirmation.</summary>
/// <param name="Start">True to start, false to stop.</param>
/// <param name="Name">Service key.</param>
/// <param name="DisplayName">What the user reads.</param>
public sealed record ServiceAction(bool Start, string Name, string DisplayName);

/// <summary>
/// System → Services: every service the platform lists (Windows services, systemd units, launchd jobs) with state,
/// start mode, process and account; sortable and filterable. Where the session can control services, the selected
/// one can be started or stopped behind a confirmation; a refusal (usually missing elevation) shows the OS message.
/// </summary>
public sealed partial class ServicesPageViewModel : SystemListPageViewModel<ServiceInfo, ServiceRowViewModel>
{
    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    /// <param name="background">Runs reads and actions off the UI thread; null uses the thread pool (tests run them inline).</param>
    public ServicesPageViewModel(IHelmSession session, Action<Action>? post = null, Action<Action>? background = null)
        : base("services", "Services", session, post, background,
            [("name", "NAME", false), ("state", "STATE", false), ("startup", "STARTUP", false), ("pid", "PID", true),
                ("account", "ACCOUNT", false)], "name")
    {
    }

    public ListColumnViewModel NameColumn => Columns[0];
    public ListColumnViewModel StateColumn => Columns[1];
    public ListColumnViewModel StartupColumn => Columns[2];
    public ListColumnViewModel PidColumn => Columns[3];
    public ListColumnViewModel AccountColumn => Columns[4];

    /// <summary>The session can start and stop services (it may still be refused without elevation).</summary>
    public bool CanControl => Session.CanControlServices;

    /// <summary>Why the buttons may be refused, or why there are none.</summary>
    public string ControlNote => !CanControl
        ? "Starting and stopping services is not available here."
        : Session.Collector.IsElevated
            ? ""
            : "Starting and stopping usually needs administrator rights; HELM is not elevated, so the system may refuse.";

    public bool HasControlNote => ControlNote.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming), nameof(ConfirmText), nameof(ConfirmButtonText))]
    public partial ServiceAction? PendingAction { get; private set; }

    public bool IsConfirming => PendingAction is not null;

    /// <summary>"Stop Print Spooler (Spooler)? …".</summary>
    public string ConfirmText => PendingAction is not { } action ? ""
        : action.Start
            ? $"Start {Describe(action)}?"
            : $"Stop {Describe(action)}? Programs that depend on it may stop working until it runs again.";

    public string ConfirmButtonText => PendingAction is { Start: true } ? "Start" : "Stop";

    /// <summary>A start or stop is running.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RequestStartCommand), nameof(RequestStopCommand))]
    public partial bool IsActing { get; private set; }

    /// <summary>What the last action did, or the system's reason for refusing it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionMessage))]
    public partial string ActionMessage { get; private set; } = "";

    public bool HasActionMessage => ActionMessage.Length > 0;

    [ObservableProperty]
    public partial bool ActionFailed { get; private set; }

    public bool HasSelection => SelectedRow is not null;

    public bool CanStart => CanControl && SelectedRow is { IsStopped: true } && !IsActing;

    public bool CanStop => CanControl && SelectedRow is { IsRunning: true } && !IsActing;

    /// <summary>The service manager's reason when it could not be queried; otherwise why there is no list at all.</summary>
    protected override string UnsupportedText => Session.ServicesUnavailableReason is { Length: > 0 } reason
        ? "The service list could not be read: " + reason
        : $"Services cannot be listed here: HELM has no service list for {PlatformText()} yet, or the collector it " +
            "is connected to is an older version without one.";

    protected override IReadOnlyList<ServiceInfo>? Fetch() => Session.GetServices();

    protected override ServiceRowViewModel CreateRow(ServiceInfo item, ServiceRowViewModel? previous) => new(item);

    protected override string ItemKey(ServiceInfo item) => item.Name;

    protected override string RowKey(ServiceRowViewModel row) => row.Name;

    protected override bool Matches(ServiceRowViewModel row, string filter) =>
        row.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.StateText.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
        (row.Service.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (row.Service.ProcessId is { } pid && pid.ToString(CultureInfo.InvariantCulture) == filter);

    protected override int Compare(ServiceRowViewModel a, ServiceRowViewModel b, string column) => column switch
    {
        "state" => a.StateRank.CompareTo(b.StateRank),
        "startup" => a.StartModeRank.CompareTo(b.StartModeRank),
        "pid" => (a.Service.ProcessId ?? -1).CompareTo(b.Service.ProcessId ?? -1),
        "account" => string.Compare(a.Service.Account, b.Service.Account, StringComparison.OrdinalIgnoreCase),
        _ => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase),
    };

    protected override string Count(IReadOnlyList<ServiceRowViewModel> all, int shown, bool filtered)
    {
        var running = all.Count(static r => r.IsRunning);
        return (filtered ? shown.ToString(CultureInfo.InvariantCulture) + " of " : "") +
            all.Count.ToString(CultureInfo.InvariantCulture) + " services · " +
            running.ToString(CultureInfo.InvariantCulture) + " running";
    }

    /// <summary>A reconnected collector may offer control now (or no longer).</summary>
    protected override void OnLoaded()
    {
        OnPropertyChanged(nameof(MessageText)); // the reason may change while the list stays unavailable
        OnPropertyChanged(nameof(CanControl));
        OnPropertyChanged(nameof(ControlNote));
        OnPropertyChanged(nameof(HasControlNote));
        NotifyActions();
    }

    partial void OnIsActingChanged(bool value) => NotifyActions();

    /// <summary>The selection moved: actions follow it; a pending confirmation is for the old one, so it is dropped.</summary>
    protected override void OnSelectionChanged()
    {
        if (PendingAction is { } pending && SelectedRow?.Name != pending.Name)
        {
            PendingAction = null;
        }

        NotifyActions();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void RequestStart() => Request(start: true);

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void RequestStop() => Request(start: false);

    [RelayCommand]
    private void CancelAction() => PendingAction = null;

    [RelayCommand]
    private void ConfirmAction()
    {
        if (PendingAction is not { } action)
        {
            return;
        }

        PendingAction = null;
        IsActing = true;
        ActionMessage = (action.Start ? "Starting " : "Stopping ") + action.DisplayName + " …";
        ActionFailed = false;
        Background(() =>
        {
            var succeeded = Session.TryControlService(action.Name, action.Start, out var failure);
            Post(() => Done(action, succeeded, failure));
        });
    }

    private void Request(bool start)
    {
        if (SelectedRow is { } row)
        {
            ActionMessage = "";
            ActionFailed = false;
            PendingAction = new ServiceAction(start, row.Name, row.DisplayName);
        }
    }

    private void Done(ServiceAction action, bool succeeded, string? failure)
    {
        IsActing = false;
        ActionFailed = !succeeded;
        ActionMessage = succeeded
            ? (action.Start ? "Started " : "Stopped ") + Describe(action) + "."
            : string.IsNullOrWhiteSpace(failure)
                ? "Could not " + (action.Start ? "start " : "stop ") + Describe(action) + "."
                : failure;
        RefreshSoon();
    }

    private void NotifyActions()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
        RequestStartCommand.NotifyCanExecuteChanged();
        RequestStopCommand.NotifyCanExecuteChanged();
    }

    private string PlatformText() => Session.PlatformName switch
    {
        "windows" => "Windows",
        "linux" => "Linux",
        "macos" => "macOS",
        var other => other,
    };

    private static string Describe(ServiceAction action) =>
        string.Equals(action.DisplayName, action.Name, StringComparison.Ordinal)
            ? action.Name
            : action.DisplayName + " (" + action.Name + ")";
}
