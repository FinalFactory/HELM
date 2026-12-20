namespace Helm.App.Graphs;

/// <summary>
/// A graph's vertices sampled once per pixel column: the per-column view that page tests written before
/// <see cref="HistoryVertices"/> assert on ("the graph loaded data across its width", "this column is a gap").
/// Built on access only; drawing never uses it.
/// </summary>
internal sealed class PixelColumns
{
    private readonly HistoryVertices _vertices;

    public PixelColumns(HistoryVertices vertices, int count)
    {
        _vertices = vertices;
        Count = Math.Max(0, count);
    }

    /// <summary>Pixel columns of the plot.</summary>
    public int Count { get; }

    public double Peak => _vertices.Peak;

    /// <summary>The average drawn nearest to each column's centre; NaN in gaps.</summary>
    public ReadOnlySpan<double> Average
    {
        get
        {
            var values = new double[Count];
            for (var i = 0; i < values.Length; i++)
            {
                var index = _vertices.IndexAt((i + 0.5) / Count);
                values[i] = index < 0 ? double.NaN : _vertices.Average[index];
            }

            return values;
        }
    }

    /// <summary>Column under a horizontal position 0–1.</summary>
    public int IndexAt(double x) => Count == 0 ? -1 : Math.Clamp((int)(x * Count), 0, Count - 1);
}
