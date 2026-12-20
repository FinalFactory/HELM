using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.ViewModels.Incidents;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>
/// Analyze → Incidents (spec section 12): every recorded "it felt slow" moment, newest first, with the selected one in
/// full: its sentence, the evidence, what HELM could not see, and the busiest applications then. Incidents come from
/// the user ("That was slow just now"), hung windows, stall pressure and alerts.
/// </summary>
public sealed partial class IncidentsPageViewModel : PageViewModel
{
    private readonly IHelmSession _session;
    private readonly UiCoalescer _recorded;
    private readonly UiCoalescer _settings;
    private ValueFormatter _formatter;
    private bool _active;
    private bool _dirty = true;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher.</param>
    public IncidentsPageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("incidents", "Incidents")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _formatter = ValueFormatter.From(session.Settings.Display);
        _recorded = new UiCoalescer(OnRecorded, post);
        _settings = new UiCoalescer(OnSettingsChanged, post);
        session.IncidentRecorded += OnIncidentRecorded;
        session.SettingsChanged += _settings.Request;
        Refresh();
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    /// <summary>Newest first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIncidents), nameof(IsEmpty), nameof(CountText), nameof(DetailHint))]
    public partial IReadOnlyList<IncidentItemViewModel> Items { get; private set; } = [];

    /// <summary>What the detail panel says while nothing is selected.</summary>
    public string DetailHint => IsEmpty ? "Nothing recorded yet." : "Select an incident to see what HELM found.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial IncidentItemViewModel? Selected { get; private set; }

    public bool HasSelection => Selected is not null;

    public bool HasIncidents => Items.Count > 0;

    public bool IsEmpty => Items.Count == 0;

    /// <summary>"12 incidents".</summary>
    public string CountText => Items.Count == 1 ? "1 incident"
        : Items.Count.ToString(CultureInfo.InvariantCulture) + " incidents";

    /// <summary>What the empty list means and how to fill it.</summary>
    public string EmptyText { get; } =
        "No incidents yet. When something felt slow, press \"That was slow just now\" in the title bar: HELM keeps the " +
        "last seconds of every sensor and records what stood out. Hung windows, stall pressure and alerts are " +
        "recorded on their own.";

    /// <summary>Raised with the moment of the selected incident ("Show in History").</summary>
    public event Action<DateTimeOffset>? MomentRequested;

    /// <summary>Times ("12 min ago") are rebuilt when the page is shown.</summary>
    public override void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            Refresh();
        }
    }

    /// <summary>Selects an incident by id (a marker or the toast opened it); unknown ids keep the selection.</summary>
    public void Select(Guid id)
    {
        if (_dirty)
        {
            Refresh();
        }

        if (Items.FirstOrDefault(i => i.Id == id) is { } item)
        {
            Select(item);
        }
    }

    /// <summary>Rebuilds the list from <see cref="IHelmSession.Incidents"/>, keeping the selection.</summary>
    public void Refresh()
    {
        _dirty = false;
        var incidents = _session.Incidents;
        var latest = _session.Latest;
        var now = latest.Sequence > 0 ? latest.Time : DateTimeOffset.UtcNow;
        var selectedId = Selected?.Id;
        var items = new List<IncidentItemViewModel>(incidents.Count);
        foreach (var incident in incidents.OrderByDescending(static i => i.Time))
        {
            items.Add(new IncidentItemViewModel(incident, now, _formatter, Select));
        }

        Items = items;
        var selected = items.FirstOrDefault(i => i.Id == selectedId) ?? (items.Count > 0 ? items[0] : null);
        Selected = null;
        if (selected is not null)
        {
            Select(selected);
        }
    }

    [RelayCommand]
    private void ShowInHistory()
    {
        if (Selected is { } selected)
        {
            MomentRequested?.Invoke(selected.Time);
        }
    }

    private void Select(IncidentItemViewModel item)
    {
        foreach (var other in Items)
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        Selected = item;
    }

    private void OnIncidentRecorded(Core.Diagnosis.Incident incident) => _recorded.Request();

    private void OnRecorded()
    {
        // Hidden pages only remember that the list is stale; the next look rebuilds it.
        if (_active)
        {
            Refresh();
        }
        else
        {
            _dirty = true;
        }
    }

    private void OnSettingsChanged()
    {
        _formatter = ValueFormatter.From(_session.Settings.Display);
        _dirty = true;
        if (_active)
        {
            Refresh();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.IncidentRecorded -= OnIncidentRecorded;
            _session.SettingsChanged -= _settings.Request;
        }

        base.Dispose(disposing);
    }
}
