using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Helm.App.Diagnostics;

namespace Helm.App.Graphs;

/// <summary>
/// Per-logical-processor utilization as a row of cells whose opacity follows the load (mockup "Threads" strip).
/// More than <see cref="MaxColumns"/> processors wrap into several even rows. Unavailable values leave the cell empty.
/// </summary>
public sealed class CoreHeatStrip : Control
{
    /// <summary>Utilization per logical processor in percent (0–100); NaN for unavailable.</summary>
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<CoreHeatStrip, IReadOnlyList<double>?>(nameof(Values));

    public static readonly StyledProperty<IBrush?> CellBrushProperty =
        AvaloniaProperty.Register<CoreHeatStrip, IBrush?>(nameof(CellBrush), new SolidColorBrush(0xFF4FD1E0));

    public static readonly StyledProperty<IBrush?> EmptyBrushProperty =
        AvaloniaProperty.Register<CoreHeatStrip, IBrush?>(nameof(EmptyBrush), new SolidColorBrush(0xFF1A202A));

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<CoreHeatStrip, int>(nameof(MaxColumns), 32);

    public const double CellHeight = 14;
    public const double Gap = 2;

    static CoreHeatStrip()
    {
        AffectsRender<CoreHeatStrip>(ValuesProperty, CellBrushProperty, EmptyBrushProperty);
        AffectsMeasure<CoreHeatStrip>(ValuesProperty, MaxColumnsProperty);
    }

    public IReadOnlyList<double>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IBrush? CellBrush
    {
        get => GetValue(CellBrushProperty);
        set => SetValue(CellBrushProperty, value);
    }

    public IBrush? EmptyBrush
    {
        get => GetValue(EmptyBrushProperty);
        set => SetValue(EmptyBrushProperty, value);
    }

    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    /// <summary>Rows and columns for <paramref name="count"/> cells: rows of equal length, at most <paramref name="maxColumns"/> wide.</summary>
    public static (int Rows, int Columns) GetLayout(int count, int maxColumns)
    {
        if (count <= 0)
        {
            return (0, 0);
        }

        maxColumns = Math.Max(1, maxColumns);
        var rows = (count + maxColumns - 1) / maxColumns;
        var columns = (count + rows - 1) / rows;
        return (rows, columns);
    }

    /// <summary>Cell opacity for a load in percent: a faint floor keeps idle cells visible (as in the mockup).</summary>
    public static double GetOpacity(double percent) =>
        double.IsNaN(percent) ? 0 : Math.Clamp(percent / 100, 0.04, 1);

    protected override Size MeasureOverride(Size availableSize)
    {
        var (rows, _) = GetLayout(Values?.Count ?? 0, MaxColumns);
        var height = rows == 0 ? CellHeight : rows * CellHeight + (rows - 1) * Gap;
        return new Size(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, height);
    }

    public override void Render(DrawingContext context)
    {
        using var measure = PerfCounters.Start(PerfCounter.HeatStripRender);
        var values = Values;
        var (rows, columns) = GetLayout(values?.Count ?? 0, MaxColumns);
        if (values is null || rows == 0)
        {
            return;
        }

        var width = (Bounds.Width - (columns - 1) * Gap) / columns;
        if (width <= 0)
        {
            return;
        }

        var cell = CellBrush;
        for (var i = 0; i < values.Count; i++)
        {
            var rect = new Rect((i % columns) * (width + Gap), (i / columns) * (CellHeight + Gap), width, CellHeight);
            context.DrawRectangle(EmptyBrush, null, rect, 1, 1);
            var opacity = GetOpacity(values[i]);
            if (opacity > 0 && cell is not null)
            {
                // Opacity is pushed instead of creating a brush per cell, so a redraw allocates nothing.
                using (context.PushOpacity(opacity))
                {
                    context.DrawRectangle(cell, null, rect, 1, 1);
                }
            }
        }
    }
}
