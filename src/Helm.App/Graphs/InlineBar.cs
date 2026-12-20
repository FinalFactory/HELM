using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Helm.App.Diagnostics;

namespace Helm.App.Graphs;

/// <summary>A thin bar under a table value (process CPU and memory): a track and a fill for a fraction 0–1.</summary>
public sealed class InlineBar : Control
{
    public static readonly StyledProperty<double> FractionProperty =
        AvaloniaProperty.Register<InlineBar, double>(nameof(Fraction));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<InlineBar, IBrush?>(nameof(Fill), new SolidColorBrush(0xFF4FD1E0));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<InlineBar, IBrush?>(nameof(Track), new SolidColorBrush(0xFF1A202A));

    static InlineBar()
    {
        AffectsRender<InlineBar>(FractionProperty, FillProperty, TrackProperty);
    }

    public double Fraction
    {
        get => GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, 2);

    public override void Render(DrawingContext context)
    {
        using var measure = PerfCounters.Start(PerfCounter.InlineBarRender);
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Track ?? Brushes.Transparent, bounds);
        var fraction = double.IsNaN(Fraction) ? 0 : Math.Clamp(Fraction, 0, 1);
        if (fraction > 0 && Fill is { } fill)
        {
            context.FillRectangle(fill, new Rect(0, 0, bounds.Width * fraction, bounds.Height));
        }
    }
}
