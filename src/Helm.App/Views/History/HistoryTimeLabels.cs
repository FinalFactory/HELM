using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.History;

namespace Helm.App.Views.History;

/// <summary>
/// The one time axis under all graphs of the History page (the graphs hide their own tick labels). Uses the same
/// ticks as <see cref="TimeGraph"/>, so labels sit under the graphs' dashed tick lines: ages ("1 h", "now") while
/// live, wall-clock times ("14:02:10") while zoomed, where the right edge is not "now".
/// </summary>
/// <remarks>Labels are rebuilt only when the axis, the zoom, the width or (zoomed) the right edge changes.</remarks>
public sealed class HistoryTimeLabels : Control
{
    public static readonly StyledProperty<HistoryTimeline?> TimelineProperty =
        AvaloniaProperty.Register<HistoryTimeLabels, HistoryTimeline?>(nameof(Timeline));

    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<HistoryTimeLabels, IBrush?>(nameof(LabelBrush), new SolidColorBrush(0xFF7C8798));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<HistoryTimeLabels, IBrush?>(nameof(AccentBrush), new SolidColorBrush(0xFF4FD1E0));

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<HistoryTimeLabels>();

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<HistoryTimeLabels, double>(nameof(FontSize), 11);

    private readonly List<(double X, string Label, FormattedText Text, TickAnchor Anchor)> _labels = [];
    private HistoryTimeline? _subscribed;
    private bool _dirty = true;
    private double _builtWidth;

    static HistoryTimeLabels()
    {
        AffectsRender<HistoryTimeLabels>(LabelBrushProperty, AccentBrushProperty, FontFamilyProperty, FontSizeProperty);
    }

    public HistoryTimeline? Timeline
    {
        get => GetValue(TimelineProperty);
        set => SetValue(TimelineProperty, value);
    }

    public IBrush? LabelBrush
    {
        get => GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    /// <summary>The label texts left to right, for tests.</summary>
    internal IReadOnlyList<string> LabelTexts
    {
        get
        {
            Rebuild(Bounds.Width);
            return [.. _labels.Select(static l => l.Label)];
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TimelineProperty)
        {
            if (VisualRoot is not null)
            {
                Subscribe(change.GetNewValue<HistoryTimeline?>());
            }

            Invalidate();
        }
        else if (change.Property == LabelBrushProperty || change.Property == AccentBrushProperty ||
                 change.Property == FontFamilyProperty || change.Property == FontSizeProperty)
        {
            _dirty = true;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(Timeline);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Subscribe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, FontSize + 9);

    public override void Render(DrawingContext context)
    {
        Rebuild(Bounds.Width);
        foreach (var (x, _, text, anchor) in _labels)
        {
            var left = anchor switch
            {
                TickAnchor.Start => x,
                TickAnchor.End => x - text.Width,
                _ => x - text.Width / 2,
            };
            context.DrawText(text, new Point(left, 5));
        }
    }

    private void Rebuild(double width)
    {
        if (!_dirty && width == _builtWidth)
        {
            return;
        }

        _dirty = false;
        _builtWidth = width;
        _labels.Clear();
        if (Timeline is not { } timeline || width < 2)
        {
            return;
        }

        var typeface = new Typeface(FontFamily);
        var zoomed = timeline.IsZoomed;
        foreach (var tick in timeline.Axis.GetTicks(width, FontSize * 0.6))
        {
            // Zoomed, the right edge is the end of the range, not "now": every label is a clock time.
            var label = zoomed ? ValueFormatter.FormatClock(timeline.Now - tick.Age) : tick.Label;
            var brush = tick.IsNow && !zoomed ? AccentBrush : LabelBrush;
            _labels.Add((tick.X * width, label, new FormattedText(label, CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, FontSize, brush), tick.Anchor));
        }
    }

    private void Invalidate()
    {
        _dirty = true;
        InvalidateVisual();
    }

    private void Subscribe(HistoryTimeline? timeline)
    {
        if (ReferenceEquals(timeline, _subscribed))
        {
            return;
        }

        if (_subscribed is not null)
        {
            _subscribed.PropertyChanged -= OnTimelineChanged;
        }

        _subscribed = timeline;
        if (timeline is not null)
        {
            timeline.PropertyChanged += OnTimelineChanged;
        }
    }

    private void OnTimelineChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Live, a new right edge leaves age labels unchanged; zoomed, the edge only moves with a new zoom.
        if (e.PropertyName is nameof(HistoryTimeline.Axis) or nameof(HistoryTimeline.IsZoomed) ||
            (e.PropertyName == nameof(HistoryTimeline.Now) && _subscribed is { IsZoomed: true }))
        {
            Invalidate();
        }
    }
}
