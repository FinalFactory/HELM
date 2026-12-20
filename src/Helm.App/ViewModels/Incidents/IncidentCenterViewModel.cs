using System.Collections.Concurrent;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Core.Diagnosis;
using Helm.Runtime;

namespace Helm.App.ViewModels.Incidents;

/// <summary>The notice in the window corner when an incident was recorded (or "that was slow" could not be).</summary>
public sealed partial class IncidentToastViewModel : ObservableObject
{
    private readonly Action _dismiss;
    private readonly Action<Guid> _open;

    internal IncidentToastViewModel(Action dismiss, Action<Guid> open)
    {
        _dismiss = dismiss;
        _open = open;
    }

    [ObservableProperty]
    public partial bool IsVisible { get; internal set; }

    /// <summary>"INCIDENT RECORDED", "MARKED AS SLOW", "NOT RECORDED".</summary>
    [ObservableProperty]
    public partial string Heading { get; internal set; } = "";

    /// <summary>The incident's sentence, or why nothing was recorded.</summary>
    [ObservableProperty]
    public partial string Text { get; internal set; } = "";

    /// <summary>"14:03:12 · HANG".</summary>
    [ObservableProperty]
    public partial string Detail { get; internal set; } = "";

    /// <summary>A problem rather than a recorded incident: no "Open" and a muted bar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpen))]
    public partial Guid? IncidentId { get; internal set; }

    public bool CanOpen => IncidentId is not null;

    [RelayCommand]
    private void Dismiss() => _dismiss();

    [RelayCommand]
    private void Open()
    {
        if (IncidentId is { } id)
        {
            _dismiss();
            _open(id);
        }
    }
}

/// <summary>
/// Incidents in the shell (spec section 12): the title bar's "That was slow just now" (it records the last seconds
/// through <see cref="IHelmSession.MarkSlowNow"/> off the UI thread, since a remote collector answers over IPC) and
/// the toast when an incident is recorded. Alert incidents get no toast of their own: the alert toast already shows.
/// </summary>
/// <remarks>
/// <see cref="IHelmSession.IncidentRecorded"/> arrives on a background thread; incidents are queued and drained on the
/// UI thread in one coalesced update.
/// </remarks>
public sealed partial class IncidentCenterViewModel : ObservableObject, IDisposable
{
    /// <summary>How long the toast stays.</summary>
    public static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(8);

    private readonly IHelmSession _session;
    private readonly Action<Action>? _post;
    private readonly Action<Action> _background;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly ConcurrentQueue<Incident> _recorded = new();
    private readonly UiCoalescer _drain;
    private IDisposable? _toastTimer;
    private bool _disposed;

    /// <param name="session">Data source.</param>
    /// <param name="open">Opens an incident (the Incidents page).</param>
    /// <param name="post">Queues work on the UI thread; null uses the dispatcher.</param>
    /// <param name="schedule">Runs an action once after a delay on the UI thread; null uses a dispatcher timer.</param>
    /// <param name="background">Runs work off the UI thread; null uses the thread pool (tests run it inline).</param>
    public IncidentCenterViewModel(IHelmSession session, Action<Guid> open, Action<Action>? post = null,
        Func<TimeSpan, Action, IDisposable>? schedule = null, Action<Action>? background = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(open);
        _session = session;
        _post = post;
        _schedule = schedule ?? RunOnce;
        _background = background ?? (static work => ThreadPool.QueueUserWorkItem(static w => w(), work, false));
        Toast = new IncidentToastViewModel(HideToast, open);
        _drain = new UiCoalescer(Drain, post);
        session.IncidentRecorded += OnIncidentRecorded;
    }

    public IncidentToastViewModel Toast { get; }

    /// <summary>A "that was slow" request is under way (the button is disabled meanwhile).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MarkSlowNowCommand))]
    public partial bool IsMarking { get; private set; }

    /// <summary>No toasts while the Incidents page is shown: the list already shows what was recorded.</summary>
    public bool SuppressToasts { get; set; }

    /// <summary>The id of the last incident a toast showed, so the event and the call's result show it once.</summary>
    private Guid? LastShown { get; set; }

    /// <summary>"That was slow just now": records an incident from the last seconds of data.</summary>
    [RelayCommand(CanExecute = nameof(CanMarkSlowNow))]
    public void MarkSlowNow()
    {
        if (IsMarking)
        {
            return;
        }

        IsMarking = true;
        _background(() =>
        {
            Incident? incident;
            string? problem = null;
            try
            {
                incident = _session.MarkSlowNow();
            }
            catch (ObjectDisposedException)
            {
                // The app is shutting down.
                incident = null;
                problem = "HELM is shutting down.";
            }

            Post(() => OnMarked(incident, problem));
        });
    }

    private bool CanMarkSlowNow() => !IsMarking;

    private void OnMarked(Incident? incident, string? problem)
    {
        IsMarking = false;
        if (_disposed)
        {
            return;
        }

        if (incident is null)
        {
            ShowProblem(problem ?? "This collector does not record incidents (it may be an older version).");
            return;
        }

        // Shown even on the Incidents page: the user asked and should see that it worked.
        ShowIncident(incident, userMarked: true);
    }

    private void OnIncidentRecorded(Incident incident)
    {
        _recorded.Enqueue(incident);
        _drain.Request();
    }

    private void Drain()
    {
        Incident? latest = null;
        while (_recorded.TryDequeue(out var incident))
        {
            if (incident.Kind != IncidentKind.Alert)
            {
                latest = incident;
            }
        }

        if (latest is not null && !SuppressToasts && !_disposed && LastShown != latest.Id)
        {
            ShowIncident(latest, userMarked: latest.Kind == IncidentKind.UserMarked);
        }
    }

    private void ShowIncident(Incident incident, bool userMarked)
    {
        LastShown = incident.Id;
        var now = _session.Latest is { Sequence: > 0 } latest ? latest.Time : incident.Time;
        Toast.Heading = userMarked ? "MARKED AS SLOW" : "INCIDENT RECORDED";
        Toast.Text = incident.Summary;
        var findings = incident.Evidence.Count;
        Toast.Detail = ValueFormatter.FormatMoment(incident.Time, now) + " · " + IncidentText.KindLabel(incident.Kind) +
            (findings == 0 ? ""
                : findings == 1 ? " · 1 finding"
                : " · " + findings.ToString(System.Globalization.CultureInfo.InvariantCulture) + " findings");
        Toast.IncidentId = incident.Id;
        Show();
    }

    private void ShowProblem(string text)
    {
        Toast.Heading = "NOT RECORDED";
        Toast.Text = text;
        Toast.Detail = "";
        Toast.IncidentId = null;
        Show();
    }

    private void Show()
    {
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

    private static IDisposable RunOnce(TimeSpan delay, Action action) => DispatcherTimer.RunOnce(action, delay);

    public void Dispose()
    {
        _disposed = true;
        _session.IncidentRecorded -= OnIncidentRecorded;
        _toastTimer?.Dispose();
        _toastTimer = null;
    }
}
