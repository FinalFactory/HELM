using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Runtime;

namespace Helm.App.ViewModels.Alerts;

/// <summary>The notice in the window corner when an alert starts. Hides itself after <see cref="AlertCenterViewModel.ToastDuration"/>.</summary>
public sealed partial class AlertToastViewModel : ObservableObject
{
    private readonly Action _dismiss;

    internal AlertToastViewModel(Action dismiss) => _dismiss = dismiss;

    [ObservableProperty]
    public partial bool IsVisible { get; internal set; }

    [ObservableProperty]
    public partial AlertItemViewModel? Alert { get; internal set; }

    [RelayCommand]
    private void Dismiss() => _dismiss();
}

/// <summary>
/// Alerts in the shell: the status bar indicator (count of firing alerts in the warning colour, quiet when none), its
/// flyout list of firing and recent alerts, and the toast when an alert starts. Desktop notifications are not built
/// yet; <see cref="Runtime.Settings.AlertSettings.DesktopNotifications"/> has no effect so far.
/// </summary>
/// <remarks>
/// <see cref="IHelmSession.AlertChanged"/> arrives on the sampling thread; events are queued and drained on the UI
/// thread in one coalesced update.
/// </remarks>
public sealed partial class AlertCenterViewModel : ObservableObject, IDisposable
{
    /// <summary>How long the toast stays.</summary>
    public static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(6);

    private readonly IHelmSession _session;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly ConcurrentQueue<AlertEvent> _changes = new();
    private readonly UiCoalescer _alerts;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _settings;
    private ValueFormatter _formatter;
    private IDisposable? _toastTimer;

    /// <param name="session">Data source.</param>
    /// <param name="post">Queues work on the UI thread; null uses the dispatcher.</param>
    /// <param name="schedule">Runs an action once after a delay on the UI thread; null uses a dispatcher timer.</param>
    public AlertCenterViewModel(IHelmSession session, Action<Action>? post = null,
        Func<TimeSpan, Action, IDisposable>? schedule = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _schedule = schedule ?? RunOnce;
        _formatter = ValueFormatter.From(session.Settings.Display);
        Toast = new AlertToastViewModel(HideToast);
        _alerts = new UiCoalescer(DrainChanges, post);
        _samples = new UiCoalescer(RefreshWhileOpen, post);
        _settings = new UiCoalescer(ApplySettings, post);
        session.AlertChanged += OnAlertChanged;
        session.SettingsChanged += _settings.Request;
        Refresh();
    }

    public AlertToastViewModel Toast { get; }

    /// <summary>Firing alerts first, then those that ended recently, newest first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAny), nameof(IsEmpty))]
    public partial IReadOnlyList<AlertItemViewModel> Items { get; private set; } = [];

    public bool HasAny => Items.Count > 0;

    public bool IsEmpty => Items.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActive), nameof(IndicatorText), nameof(HasActiveWarning))]
    public partial int ActiveCount { get; private set; }

    public bool HasActive => ActiveCount > 0;

    /// <summary>A critical alert fires: the indicator is red rather than amber.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWarning))]
    public partial bool HasActiveCritical { get; private set; }

    /// <summary>Alerts fire and none is critical: the indicator is amber.</summary>
    public bool HasActiveWarning => HasActive && !HasActiveCritical;

    /// <summary>"2 alerts" while alerts fire, "no alerts" otherwise.</summary>
    public string IndicatorText => ActiveCount switch
    {
        0 => "no alerts",
        1 => "1 alert",
        _ => ActiveCount.ToString(CultureInfo.InvariantCulture) + " alerts",
    };

    [ObservableProperty]
    public partial bool IsListOpen { get; set; }

    partial void OnIsListOpenChanged(bool value)
    {
        // "active for 2 min" moves with time, but only matters while somebody looks at it.
        if (value)
        {
            _session.SampleArrived += _samples.Request;
        }
        else
        {
            _session.SampleArrived -= _samples.Request;
        }
    }

    [RelayCommand]
    private void ToggleList()
    {
        IsListOpen = !IsListOpen;
        if (IsListOpen)
        {
            // The list shows the same alert; the toast would only cover it.
            HideToast();
            Refresh();
        }
    }

    [RelayCommand]
    public void CloseList() => IsListOpen = false;

    /// <summary>Rebuilds the list from <see cref="IHelmSession.Alerts"/>.</summary>
    public void Refresh()
    {
        var alerts = _session.Alerts;
        var snapshot = _session.Latest;
        var now = snapshot.Sequence > 0 ? snapshot.Time : DateTimeOffset.UtcNow;
        var rules = _session.Settings.Alerts;
        var items = new List<AlertItemViewModel>(alerts.Count);
        var active = 0;
        var critical = false;
        foreach (var alert in alerts.OrderByDescending(static a => a.IsActive).ThenByDescending(static a => a.Started))
        {
            items.Add(AlertItemViewModel.Create(alert, snapshot.Catalog, _formatter, rules, now));
            if (alert.IsActive)
            {
                active++;
                critical |= alert.Severity == Runtime.Settings.AlertSeverity.Critical;
            }
        }

        Items = items;
        HasActiveCritical = critical;
        ActiveCount = active;
    }

    private void OnAlertChanged(AlertEvent alert)
    {
        _changes.Enqueue(alert);
        _alerts.Request();
    }

    private void DrainChanges()
    {
        AlertEvent? started = null;
        while (_changes.TryDequeue(out var alert))
        {
            if (alert.IsActive)
            {
                started = alert;
            }
            else if (Toast.Alert?.Alert is { } shown && shown.RuleId == alert.RuleId && shown.Started == alert.Started)
            {
                // The alert the toast shows has ended: the toast has nothing left to say.
                HideToast();
            }
        }

        Refresh();
        if (started is not null)
        {
            ShowToast(started);
        }
    }

    private void ShowToast(AlertEvent alert)
    {
        var snapshot = _session.Latest;
        Toast.Alert = AlertItemViewModel.Create(alert, snapshot.Catalog, _formatter, _session.Settings.Alerts,
            snapshot.Sequence > 0 ? snapshot.Time : alert.Started);
        Toast.IsVisible = true;
        _toastTimer?.Dispose();
        _toastTimer = _schedule(ToastDuration, HideToast);
    }

    private void HideToast()
    {
        _toastTimer?.Dispose();
        _toastTimer = null;
        Toast.IsVisible = false;
    }

    private void RefreshWhileOpen()
    {
        if (IsListOpen && HasActive)
        {
            Refresh();
        }
    }

    private void ApplySettings()
    {
        _formatter = ValueFormatter.From(_session.Settings.Display);
        Refresh();
    }

    private static IDisposable RunOnce(TimeSpan delay, Action action) => DispatcherTimer.RunOnce(action, delay);

    public void Dispose()
    {
        _session.AlertChanged -= OnAlertChanged;
        _session.SettingsChanged -= _settings.Request;
        IsListOpen = false;
        _toastTimer?.Dispose();
        _toastTimer = null;
    }
}
