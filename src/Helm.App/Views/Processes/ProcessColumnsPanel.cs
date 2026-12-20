using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Helm.App.ViewModels;

namespace Helm.App.Views.Processes;

/// <summary>
/// Lays out the process list's columns in the order of a <see cref="ProcessColumnLayout"/>, so the header and every
/// row line up and follow the user's column choice. Children declare their column with the attached
/// <see cref="ColumnProperty"/>; children of hidden columns are made invisible. Numeric columns have fixed widths
/// (<see cref="ProcessColumnSpec.Width"/>); the text columns (name, path, command line) share what is left of
/// <see cref="AvailableWidthProperty"/>, never below their minimums: when the columns do not fit, the table scrolls
/// sideways instead of squeezing them.
/// </summary>
public class ProcessColumnsPanel : Panel
{
    public static readonly StyledProperty<ProcessColumnLayout?> LayoutProperty =
        AvaloniaProperty.Register<ProcessColumnsPanel, ProcessColumnLayout?>(nameof(Layout));

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<ProcessColumnsPanel, double>(nameof(Spacing), 12);

    public static readonly AttachedProperty<ProcessColumn> ColumnProperty =
        AvaloniaProperty.RegisterAttached<ProcessColumnsPanel, Control, ProcessColumn>("Column");

    /// <summary>
    /// The width the columns may fill (the table's viewport), inherited by the header and every row so they compute
    /// the same column widths even inside a horizontally scrolling list. NaN: use the width the panel is given.
    /// </summary>
    public static readonly AttachedProperty<double> AvailableWidthProperty =
        AvaloniaProperty.RegisterAttached<ProcessColumnsPanel, Control, double>("AvailableWidth", double.NaN,
            inherits: true);

    private readonly double[] _x = new double[ProcessColumns.Count];
    private readonly double[] _width = new double[ProcessColumns.Count];

    static ProcessColumnsPanel()
    {
        AffectsMeasure<ProcessColumnsPanel>(LayoutProperty, SpacingProperty, AvailableWidthProperty);
    }

    public ProcessColumnLayout? Layout
    {
        get => GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>The layout in effect (the default when none is set).</summary>
    protected ProcessColumnLayout CurrentLayout => Layout ?? ProcessColumnLayout.Default;

    public static ProcessColumn GetColumn(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.GetValue(ColumnProperty);
    }

    public static void SetColumn(Control control, ProcessColumn value)
    {
        ArgumentNullException.ThrowIfNull(control);
        control.SetValue(ColumnProperty, value);
    }

    public static double GetAvailableWidth(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.GetValue(AvailableWidthProperty);
    }

    public static void SetAvailableWidth(Control control, double value)
    {
        ArgumentNullException.ThrowIfNull(control);
        control.SetValue(AvailableWidthProperty, value);
    }

    /// <summary>Fixed width of a column, or NaN for the flexible ones (name, path, command line).</summary>
    public static double WidthOf(ProcessColumn column) => ProcessColumns.Spec(column).Width;

    /// <summary>Left edge of a visible column after the last measure or arrange.</summary>
    public double ColumnLeft(ProcessColumn column) => _x[(int)column];

    /// <summary>Left edge of a visible column after the last measure or arrange.</summary>
    protected double ColumnX(ProcessColumn column) => _x[(int)column];

    /// <summary>Width of a visible column after the last measure or arrange.</summary>
    protected double ColumnWidth(ProcessColumn column) => _width[(int)column];

    /// <summary>The visible column at <paramref name="x"/>, or null between columns.</summary>
    protected ProcessColumn? ColumnAt(double x)
    {
        foreach (var column in CurrentLayout.Columns)
        {
            if (x >= _x[(int)column] && x < _x[(int)column] + _width[(int)column])
            {
                return column;
            }
        }

        return null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LayoutProperty)
        {
            UpdateVisibility();
        }
    }

    protected override void ChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        base.ChildrenChanged(sender, e);
        UpdateVisibility();
    }

    /// <summary>Whether a child is a column cell laid out by this panel (a subclass may host others).</summary>
    protected virtual bool IsCell(Control child) => true;

    protected override Size MeasureOverride(Size availableSize)
    {
        var total = Compute(availableSize.Width);
        var height = 0.0;
        foreach (var child in Children)
        {
            if (!child.IsVisible || !IsCell(child))
            {
                continue;
            }

            child.Measure(new Size(_width[(int)GetColumn(child)], availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        return new Size(total, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Compute(finalSize.Width);
        foreach (var child in Children)
        {
            if (child.IsVisible && IsCell(child))
            {
                var column = (int)GetColumn(child);
                child.Arrange(new Rect(_x[column], 0, _width[column], finalSize.Height));
            }
        }

        return finalSize;
    }

    /// <summary>Column positions for the width the columns may fill; returns the total width of the columns.</summary>
    private double Compute(double given)
    {
        var layout = CurrentLayout;
        var spacing = Spacing;
        var available = GetValue(AvailableWidthProperty);
        if (!double.IsFinite(available))
        {
            available = double.IsFinite(given) ? given : 0;
        }

        double fixedWidth = spacing * Math.Max(0, layout.Columns.Count - 1), flexMinimum = 0, weights = 0;
        foreach (var column in layout.Columns)
        {
            var spec = ProcessColumns.Spec(column);
            if (spec.IsFlexible)
            {
                flexMinimum += spec.MinWidth;
                weights += spec.FlexWeight;
            }
            else
            {
                fixedWidth += spec.Width;
            }
        }

        var spare = Math.Max(0, available - fixedWidth - flexMinimum);
        var x = 0.0;
        foreach (var column in layout.Columns)
        {
            var spec = ProcessColumns.Spec(column);
            var width = spec.IsFlexible
                ? spec.MinWidth + (weights > 0 ? spare * spec.FlexWeight / weights : 0)
                : spec.Width;
            _x[(int)column] = x;
            _width[(int)column] = width;
            x += width + spacing;
        }

        return Math.Max(0, x - spacing);
    }

    private void UpdateVisibility()
    {
        var layout = CurrentLayout;
        foreach (var child in Children)
        {
            if (IsCell(child))
            {
                child.IsVisible = layout.Contains(GetColumn(child));
            }
        }
    }
}
