namespace Helm.App.Graphs;

/// <summary>
/// The hover position shared by every time graph on a page (spec section 5: one cursor across all graphs). A graph
/// that the pointer moves over sets it; all graphs bound to the same instance redraw their cursor line and value.
/// UI thread only.
/// </summary>
public sealed class GraphCursor
{
    /// <summary>Horizontal position 0–1 on the shared time axis (1 = now), or null when no graph is hovered.</summary>
    public double? X { get; private set; }

    /// <summary>Raised after <see cref="X"/> changed.</summary>
    public event Action? Changed;

    public void MoveTo(double x)
    {
        x = Math.Clamp(x, 0, 1);
        if (X == x)
        {
            return;
        }

        X = x;
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (X is null)
        {
            return;
        }

        X = null;
        Changed?.Invoke();
    }
}
