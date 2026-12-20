using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Graphs;
using Helm.Core.History;

namespace Helm.App.ViewModels.History;

/// <summary>
/// What every graph of the History page shares: the history, the time axis, the moment at the right edge, the hover
/// cursor and the pinned marks. Graph rows bind to it, so one change moves all graphs together.
/// </summary>
public sealed partial class HistoryTimeline : ObservableObject
{
    public HistoryTimeline(IHistoryReader history, TimeAxis axis)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(axis);
        History = history;
        Axis = axis;
    }

    public IHistoryReader History { get; }

    public GraphCursor Cursor { get; } = new();

    public MomentMarks Marks { get; } = new();

    /// <summary>The time axis: logarithmic or linear over the chosen span, or linear over a zoomed range.</summary>
    [ObservableProperty]
    public partial TimeAxis Axis { get; set; }

    /// <summary>The moment at the right edge: the latest sample, or the end of the zoomed range.</summary>
    [ObservableProperty]
    public partial DateTimeOffset Now { get; set; }

    /// <summary>Zoomed into a range: time is linear and the right edge does not follow new samples.</summary>
    [ObservableProperty]
    public partial bool IsZoomed { get; set; }

    /// <summary>Incidents marked on every graph.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<GraphMarker> Markers { get; set; } = [];

    /// <summary>Opens what a marker stands for (a click on its head); null leaves markers inert.</summary>
    public Action<Guid>? OpenMarker { get; set; }

    /// <summary>The time at a horizontal position 0–1 of the axis (1 = <see cref="Now"/>).</summary>
    public DateTimeOffset TimeAt(double x) => Now - Axis.ToAge(x);
}
