using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Helm.App.Graphs;
using Helm.App.ViewModels.History;

namespace Helm.App.Views.History;

/// <summary>
/// Lies over the plot area of a History graph (the same rectangle as <see cref="Graphs.TimeGraph"/>'s plot) and adds
/// what the shared graph control does not do: pinned moments (A solid, B dashed, in the accent colour), the range
/// being selected, and the pointer gestures for them. A click pins a moment; a drag of more than a few pixels selects
/// a range. It also moves the shared cursor, since it receives the pointer instead of the graph below.
/// </summary>
/// <remarks>
/// Redraws when the marks change or the timeline's axis or right edge moves; brushes, pens and labels are built when
/// their properties change, so <see cref="Render"/> allocates nothing.
/// </remarks>
public sealed class HistoryOverlay : Control, ICustomHitTest
{
    public static readonly StyledProperty<HistoryTimeline?> TimelineProperty =
        AvaloniaProperty.Register<HistoryOverlay, HistoryTimeline?>(nameof(Timeline));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<HistoryOverlay, IBrush?>(nameof(AccentBrush), new SolidColorBrush(0xFF4FD1E0));

    public static readonly StyledProperty<IBrush?> LabelForegroundProperty =
        AvaloniaProperty.Register<HistoryOverlay, IBrush?>(nameof(LabelForeground), new SolidColorBrush(0xFF0B0E13));

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<HistoryOverlay>();

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<HistoryOverlay, double>(nameof(FontSize), 10);

    /// <summary>Pointer travel that turns a click into a drag.</summary>
    private const double DragThreshold = 4;

    private HistoryTimeline? _subscribed;
    private Point? _pressedAt;
    private bool _dragging;
    private bool _overMarker;

    // Drawing resources, rebuilt only when a property they depend on changes.
    private IImmutableBrush? _selectionFill;
    private IImmutableBrush? _accentFill;
    private ImmutablePen? _solidPen;
    private ImmutablePen? _dashedPen;
    private FormattedText? _labelA;
    private FormattedText? _labelB;

    static HistoryOverlay()
    {
        AffectsRender<HistoryOverlay>(AccentBrushProperty, LabelForegroundProperty, FontFamilyProperty,
            FontSizeProperty);
    }

    public HistoryOverlay()
    {
        Cursor = new Cursor(StandardCursorType.Cross);
    }

    public HistoryTimeline? Timeline
    {
        get => GetValue(TimelineProperty);
        set => SetValue(TimelineProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    /// <summary>Text on the accent-filled "A" / "B" tags.</summary>
    public IBrush? LabelForeground
    {
        get => GetValue(LabelForegroundProperty);
        set => SetValue(LabelForegroundProperty, value);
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

    /// <summary>How often <see cref="Render"/> ran; lets tests prove that marks redraw without data reloads.</summary>
    internal int RenderCount { get; private set; }

    /// <summary>The whole plot takes pointer input, also where nothing is drawn.</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TimelineProperty && VisualRoot is not null)
        {
            Subscribe(change.GetNewValue<HistoryTimeline?>());
            InvalidateVisual();
        }
        else if (change.Property == AccentBrushProperty || change.Property == LabelForegroundProperty ||
                 change.Property == FontFamilyProperty || change.Property == FontSizeProperty)
        {
            _solidPen = null;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(Timeline);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The timeline outlives the view; unsubscribing keeps it from holding detached overlays alive.
        Subscribe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Timeline is not { } timeline)
        {
            return;
        }

        // A click on an incident marker's head opens the incident instead of pinning a moment.
        var position = e.GetPosition(this);
        if (timeline.OpenMarker is { } open && MarkerAt(timeline, position) is { } marker)
        {
            open(marker.Id);
            e.Handled = true;
            return;
        }

        _pressedAt = position;
        _dragging = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Timeline is not { } timeline || Bounds.Width <= 0)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (_pressedAt is not { } start)
        {
            SetOverMarker(timeline.OpenMarker is not null && MarkerAt(timeline, position) is not null);
            if (new Rect(Bounds.Size).Contains(position))
            {
                timeline.Cursor.MoveTo(position.X / Bounds.Width);
            }
            else
            {
                timeline.Cursor.Clear();
            }

            return;
        }

        timeline.Cursor.MoveTo(Math.Clamp(position.X / Bounds.Width, 0, 1));
        if (_dragging || Math.Abs(position.X - start.X) >= DragThreshold)
        {
            _dragging = true;
            timeline.Marks.Preview(TimeAt(start.X), TimeAt(position.X));
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pressedAt is not { } start || Timeline is not { } timeline)
        {
            return;
        }

        // State is read before the capture is released: releasing it raises PointerCaptureLost, which resets it.
        var position = e.GetPosition(this);
        var dragged = _dragging;
        _pressedAt = null;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (dragged)
        {
            timeline.Marks.Select(TimeAt(start.X), TimeAt(position.X));
        }
        else
        {
            timeline.Marks.Pin(TimeAt(position.X));
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragging && Timeline is { } timeline && timeline.Marks.IsSelecting)
        {
            // A drag interrupted (window lost focus) keeps the range it reached rather than a half state.
            timeline.Marks.Select(timeline.Marks.SelectionStart!.Value, timeline.Marks.SelectionEnd!.Value);
        }

        _pressedAt = null;
        _dragging = false;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetOverMarker(false);
        if (_pressedAt is null)
        {
            Timeline?.Cursor.Clear();
        }
    }

    public override void Render(DrawingContext context)
    {
        RenderCount++;
        if (Timeline is not { } timeline || Bounds.Width < 2 || Bounds.Height < 2)
        {
            return;
        }

        EnsureResources();
        var marks = timeline.Marks;
        var height = Bounds.Height;
        if (marks.SelectionStart is { } from && marks.SelectionEnd is { } to)
        {
            var left = PixelOf(from, clampOutside: true);
            var right = PixelOf(to, clampOutside: true);
            if (left is { } l && right is { } r && r > l)
            {
                context.FillRectangle(_selectionFill!, new Rect(l, 0, r - l, height));
                context.DrawLine(_solidPen!, new Point(Math.Round(l) + 0.5, 0), new Point(Math.Round(l) + 0.5, height));
                context.DrawLine(_solidPen!, new Point(Math.Round(r) - 0.5, 0), new Point(Math.Round(r) - 0.5, height));
            }
        }

        DrawPin(context, marks.PinA, _solidPen!, _labelA!, height);
        DrawPin(context, marks.PinB, _dashedPen!, _labelB!, height);
    }

    private void DrawPin(DrawingContext context, DateTimeOffset? moment, ImmutablePen pen, FormattedText label,
        double height)
    {
        if (moment is not { } time || PixelOf(time, clampOutside: false) is not { } x)
        {
            return;
        }

        var line = Math.Round(x) + 0.5;
        context.DrawLine(pen, new Point(line, 0), new Point(line, height));

        // A small accent tag at the bottom (the shared cursor's value label sits at the top); it flips to the left of
        // the line near the right edge.
        var tagWidth = label.Width + 8;
        var tagHeight = label.Height + 2;
        var tagLeft = line + tagWidth > Bounds.Width ? line - tagWidth : line;
        context.FillRectangle(_accentFill!, new Rect(tagLeft, height - tagHeight, tagWidth, tagHeight));
        context.DrawText(label, new Point(tagLeft + 4, height - tagHeight + 1));
    }

    /// <summary>Pixel of a moment; outside the axis it is null, or the nearer edge with <paramref name="clampOutside"/>.</summary>
    private double? PixelOf(DateTimeOffset moment, bool clampOutside)
    {
        if (Timeline is not { } timeline)
        {
            return null;
        }

        var age = (timeline.Now - moment).TotalSeconds;
        var span = timeline.Axis.Span.TotalSeconds;
        if ((age < 0 || age > span) && !clampOutside)
        {
            return null;
        }

        return timeline.Axis.ToX(age) * Bounds.Width;
    }

    private GraphMarker? MarkerAt(HistoryTimeline timeline, Point position) =>
        GraphMarkers.HitTest(timeline.Markers, timeline.Axis, timeline.Now, Bounds.Width, position.X, position.Y);

    /// <summary>A hand over a marker's head, the cross (pin, select) elsewhere.</summary>
    private void SetOverMarker(bool over)
    {
        if (over == _overMarker)
        {
            return;
        }

        _overMarker = over;
        Cursor = new Cursor(over ? StandardCursorType.Hand : StandardCursorType.Cross);
    }

    private DateTimeOffset TimeAt(double pixel) =>
        Timeline!.TimeAt(Bounds.Width > 0 ? Math.Clamp(pixel / Bounds.Width, 0, 1) : 1);

    private void EnsureResources()
    {
        if (_solidPen is not null)
        {
            return;
        }

        var accent = AccentBrush?.ToImmutable() ?? new ImmutableSolidColorBrush(Colors.White);
        var color = accent is ISolidColorBrush solid ? solid.Color : Colors.White;
        _accentFill = accent;
        _selectionFill = new ImmutableSolidColorBrush(color, 0.12);
        _solidPen = new ImmutablePen(accent, 1);
        _dashedPen = new ImmutablePen(accent, 1, new ImmutableDashStyle([3, 3], 0));
        var typeface = new Typeface(FontFamily, weight: FontWeight.SemiBold);
        _labelA = new FormattedText("A", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, FontSize,
            LabelForeground);
        _labelB = new FormattedText("B", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, FontSize,
            LabelForeground);
    }

    private void Subscribe(HistoryTimeline? timeline)
    {
        if (ReferenceEquals(timeline, _subscribed))
        {
            return;
        }

        if (_subscribed is not null)
        {
            _subscribed.Marks.Changed -= InvalidateVisual;
            _subscribed.PropertyChanged -= OnTimelineChanged;
        }

        _subscribed = timeline;
        if (timeline is not null)
        {
            timeline.Marks.Changed += InvalidateVisual;
            timeline.PropertyChanged += OnTimelineChanged;
        }
    }

    private void OnTimelineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryTimeline.Axis) or nameof(HistoryTimeline.Now))
        {
            InvalidateVisual();
        }
    }
}
