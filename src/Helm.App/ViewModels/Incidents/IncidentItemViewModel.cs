using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.History;
using Helm.Core.Diagnosis;

namespace Helm.App.ViewModels.Incidents;

/// <summary>
/// One recorded incident (spec section 12) as the Incidents page shows it: the sentence, when and what triggered it,
/// the evidence, what HELM could not see, and the busiest applications then. Immutable apart from the selection;
/// rebuilt when the list changes.
/// </summary>
public sealed partial class IncidentItemViewModel : ObservableObject
{
    private readonly Action<IncidentItemViewModel> _select;

    internal IncidentItemViewModel(Incident incident, DateTimeOffset now, ValueFormatter formatter,
        Action<IncidentItemViewModel> select)
    {
        ArgumentNullException.ThrowIfNull(incident);
        ArgumentNullException.ThrowIfNull(formatter);
        Incident = incident;
        _select = select;
        TimeText = ValueFormatter.FormatMoment(incident.Time, now);
        AgoText = ValueFormatter.FormatAgo(now - incident.Time);
        DurationText = incident.Duration > TimeSpan.Zero ? ValueFormatter.FormatSpan(incident.Duration) : "";
        Processes = MomentProcessViewModel.From(incident.TopProcesses, formatter);
    }

    public Incident Incident { get; }

    public Guid Id => Incident.Id;

    public DateTimeOffset Time => Incident.Time;

    /// <summary>"MARKED", "HANG", "PRESSURE", "ALERT": the trigger, as a chip.</summary>
    public string KindText => IncidentText.KindLabel(Incident.Kind);

    /// <summary>Triggered by the system (a hang, pressure, an alert) rather than by the user: the chip carries the warning colour.</summary>
    public bool IsDetected => Incident.Kind != IncidentKind.UserMarked;

    /// <summary>One sentence: "Explorer did not respond for 1.2 s."</summary>
    public string Summary => Incident.Summary;

    /// <summary>Local time, with the date when not today ("14:03:12", "Oct 9 14:03:12").</summary>
    public string TimeText { get; }

    /// <summary>"12 min ago".</summary>
    public string AgoText { get; }

    /// <summary>How long the condition lasted ("1.2 s"), empty for a user mark.</summary>
    public string DurationText { get; }

    public bool HasDuration => DurationText.Length > 0;

    /// <summary>"14:03:12 · 12 min ago · lasted 1.2 s".</summary>
    public string MetaText => TimeText + " · " + AgoText + (HasDuration ? " · lasted " + DurationText : "");

    public IReadOnlyList<string> Evidence => Incident.Evidence;

    public bool HasEvidence => Incident.Evidence.Count > 0;

    public IReadOnlyList<string> Limitations => Incident.Limitations;

    public bool HasLimitations => Incident.Limitations.Count > 0;

    public IReadOnlyList<MomentProcessViewModel> Processes { get; }

    public bool HasProcesses => Processes.Count > 0;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => _select(this);
}

/// <summary>Texts and markers shared by every view of incidents.</summary>
public static class IncidentText
{
    public static string KindLabel(IncidentKind kind) => kind switch
    {
        IncidentKind.UserMarked => "MARKED",
        IncidentKind.Hang => "HANG",
        IncidentKind.Pressure => "PRESSURE",
        IncidentKind.Alert => "ALERT",
        _ => "INCIDENT",
    };

    /// <summary>The incidents as graph markers (Overview, History).</summary>
    public static IReadOnlyList<GraphMarker> Markers(IReadOnlyList<Incident> incidents)
    {
        ArgumentNullException.ThrowIfNull(incidents);
        var markers = new GraphMarker[incidents.Count];
        for (var i = 0; i < markers.Length; i++)
        {
            markers[i] = new GraphMarker(incidents[i].Time, incidents[i].Id);
        }

        // Newest first: the graph merges close markers into the first one it meets, the newest of a burst.
        Array.Sort(markers, static (a, b) => b.Time.CompareTo(a.Time));
        return markers;
    }
}

/// <summary>A page that marks incidents on its graphs and opens one when its marker is clicked.</summary>
public interface IOpensIncidents
{
    /// <summary>Raised with the id of the incident whose marker was clicked.</summary>
    event Action<Guid>? IncidentRequested;
}
