namespace Helm.App.Graphs;

/// <summary>A moment marked on time graphs (an incident, spec section 12: "incidents appear as markers on every time graph").</summary>
/// <param name="Time">When it happened.</param>
/// <param name="Id">What a click opens.</param>
public readonly record struct GraphMarker(DateTimeOffset Time, Guid Id);

/// <summary>
/// Placement and hit testing of <see cref="GraphMarker"/>s, shared by <see cref="TimeGraph"/> (which draws them) and
/// overlays that take the pointer instead of the graph (History). A marker is a thin line over the plot with a small
/// head at the top; the head is what a click hits, so clicks elsewhere keep their meaning (pinning a moment).
/// </summary>
public static class GraphMarkers
{
    /// <summary>Height of the clickable head at the top of the plot.</summary>
    public const double HeadHeight = 14;

    /// <summary>Half width of the clickable head (the drawn triangle is narrower).</summary>
    public const double HitHalfWidth = 6;

    /// <summary>
    /// Markers closer than this many pixels are drawn as one mark, so a burst of incidents stays readable. Markers
    /// arrive newest first, so each mark stands for the newest incident of its burst.
    /// </summary>
    public const double MinimumSpacing = 8;

    /// <summary>
    /// Position of a marker on an axis ending at <paramref name="now"/>, 0–1, or null when it lies outside the span
    /// (older than the axis reaches, or after its right edge).
    /// </summary>
    public static double? XOf(GraphMarker marker, TimeAxis axis, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(axis);
        var age = (now - marker.Time).TotalSeconds;
        if (now == default || age < 0 || age > axis.Span.TotalSeconds)
        {
            return null;
        }

        return axis.ToX(age);
    }

    /// <summary>
    /// The marker whose head contains a point of a plot <paramref name="width"/> pixels wide (y measured from the
    /// plot's top), nearest first; null when none does.
    /// </summary>
    public static GraphMarker? HitTest(IReadOnlyList<GraphMarker>? markers, TimeAxis axis, DateTimeOffset now,
        double width, double x, double y)
    {
        if (markers is null || markers.Count == 0 || width <= 0 || y < 0 || y > HeadHeight)
        {
            return null;
        }

        GraphMarker? best = null;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < markers.Count; i++)
        {
            if (XOf(markers[i], axis, now) is not { } position)
            {
                continue;
            }

            var distance = Math.Abs(position * width - x);
            if (distance <= HitHalfWidth && distance < bestDistance)
            {
                best = markers[i];
                bestDistance = distance;
            }
        }

        return best;
    }
}
