using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Helm.App.Diagnostics;
using Helm.App.Formatting;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.Graphs;

/// <summary>
/// A sensor's history on the shared time axis (spec section 5): min–max band, soft area, 1.5 px average line in the
/// metric colour, faint decade bands, grid, "now" marker in the accent colour, tick labels below and value labels to
/// the right. An optional second sensor of the same unit is drawn as a thinner line (upload next to download). The
/// line runs through <see cref="HistoryVertices"/>: groups of buckets aligned to absolute time, so it slides left as
/// time passes instead of changing shape. Draws with <see cref="DrawingContext"/> only. Data is reloaded only when
/// <see cref="Now"/>, the axis, a sensor or the size changes; pointer movement only redraws the cached geometry plus
/// the shared cursor, which snaps to the nearest vertex. There is no animation loop. Stretches to the space it gets.
/// </summary>
public sealed class TimeGraph : Control
{
    public static readonly StyledProperty<IHistoryReader?> HistoryProperty =
        AvaloniaProperty.Register<TimeGraph, IHistoryReader?>(nameof(History));

    public static readonly StyledProperty<SensorId?> SensorProperty =
        AvaloniaProperty.Register<TimeGraph, SensorId?>(nameof(Sensor));

    /// <summary>Optional second sensor of the same unit, drawn as a thinner line on the same scale.</summary>
    public static readonly StyledProperty<SensorId?> SecondarySensorProperty =
        AvaloniaProperty.Register<TimeGraph, SensorId?>(nameof(SecondarySensor));

    public static readonly StyledProperty<Color> SecondaryColorProperty =
        AvaloniaProperty.Register<TimeGraph, Color>(nameof(SecondaryColor), Color.FromRgb(0x9A, 0xA6, 0xB8));

    /// <summary>The moment at the right edge; set once per sample, which is what triggers a reload.</summary>
    public static readonly StyledProperty<DateTimeOffset> NowProperty =
        AvaloniaProperty.Register<TimeGraph, DateTimeOffset>(nameof(Now));

    public static readonly StyledProperty<TimeAxis> AxisProperty =
        AvaloniaProperty.Register<TimeGraph, TimeAxis>(nameof(Axis), TimeAxis.Default);

    public static readonly StyledProperty<Color> MetricColorProperty =
        AvaloniaProperty.Register<TimeGraph, Color>(nameof(MetricColor), Color.FromRgb(0x4F, 0xD1, 0xE0));

    /// <summary>Bottom of the value axis.</summary>
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<TimeGraph, double>(nameof(Minimum));

    /// <summary>Top of the value axis; NaN scales to the data (rounded up to a readable number).</summary>
    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<TimeGraph, double>(nameof(Maximum), double.NaN);

    public static readonly StyledProperty<bool> ShowBandProperty =
        AvaloniaProperty.Register<TimeGraph, bool>(nameof(ShowBand), true);

    /// <summary>Horizontal grid divisions: 4 draws lines at 25/50/75 %, 2 one line at 50 %, 0 none.</summary>
    public static readonly StyledProperty<int> GridDivisionsProperty =
        AvaloniaProperty.Register<TimeGraph, int>(nameof(GridDivisions), 4);

    public static readonly StyledProperty<bool> ShowValueLabelsProperty =
        AvaloniaProperty.Register<TimeGraph, bool>(nameof(ShowValueLabels), true);

    public static readonly StyledProperty<bool> ShowTickLabelsProperty =
        AvaloniaProperty.Register<TimeGraph, bool>(nameof(ShowTickLabels), true);

    /// <summary>Formats axis labels and the cursor value; null prints the raw number.</summary>
    public static readonly StyledProperty<Func<double, string>?> ValueFormatProperty =
        AvaloniaProperty.Register<TimeGraph, Func<double, string>?>(nameof(ValueFormat));

    /// <summary>Formats the value-axis labels; null uses <see cref="ValueFormat"/>.</summary>
    public static readonly StyledProperty<Func<double, string>?> AxisFormatProperty =
        AvaloniaProperty.Register<TimeGraph, Func<double, string>?>(nameof(AxisFormat));

    /// <summary>
    /// Maps the data's peak to the top of an auto-scaled axis (no <see cref="Maximum"/>), so the labels are round in
    /// the unit they print (<see cref="Formatting.ValueFormatter.ScaleCeiling"/>); null uses the decimal
    /// <see cref="GraphScale.NiceCeiling"/>.
    /// </summary>
    public static readonly StyledProperty<Func<double, double>?> ScaleCeilingProperty =
        AvaloniaProperty.Register<TimeGraph, Func<double, double>?>(nameof(ScaleCeiling));

    public static readonly StyledProperty<GraphCursor?> CursorModelProperty =
        AvaloniaProperty.Register<TimeGraph, GraphCursor?>(nameof(CursorModel));

    public static readonly StyledProperty<IBrush?> AxisBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(AxisBrush), new SolidColorBrush(0xFF222A36));

    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(GridBrush), new SolidColorBrush(0xFF1A202A));

    public static readonly StyledProperty<IBrush?> DecadeBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(DecadeBrush), new SolidColorBrush(0xFF141922));

    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(LabelBrush), new SolidColorBrush(0xFF7C8798));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(AccentBrush), new SolidColorBrush(0xFF4FD1E0));

    public static readonly StyledProperty<IBrush?> CursorBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(CursorBrush), new SolidColorBrush(0xFF9AA6B8));

    public static readonly StyledProperty<IBrush?> CursorLabelBackgroundProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(CursorLabelBackground), new SolidColorBrush(0xFF171C25));

    public static readonly StyledProperty<IBrush?> CursorLabelForegroundProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(CursorLabelForeground), new SolidColorBrush(0xFFE6EBF2));

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<TimeGraph>();

    /// <summary>Moments marked on the graph (incidents); null or empty draws none.</summary>
    public static readonly StyledProperty<IReadOnlyList<GraphMarker>?> MarkersProperty =
        AvaloniaProperty.Register<TimeGraph, IReadOnlyList<GraphMarker>?>(nameof(Markers));

    /// <summary>Colour of the markers (the warning state colour: an incident is something that went wrong).</summary>
    public static readonly StyledProperty<IBrush?> MarkerBrushProperty =
        AvaloniaProperty.Register<TimeGraph, IBrush?>(nameof(MarkerBrush), new SolidColorBrush(0xFFF2B45A));

    /// <summary>Runs with the marker's <see cref="GraphMarker.Id"/> when its head is clicked; null makes markers inert.</summary>
    public static readonly StyledProperty<ICommand?> MarkerCommandProperty =
        AvaloniaProperty.Register<TimeGraph, ICommand?>(nameof(MarkerCommand));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<TimeGraph, double>(nameof(FontSize), 11);

    private const double TickRowHeight = 20;
    private const double MinimumValueColumnWidth = 38; // 8 px gap + 30 px labels, as in the mockup
    private const double MaximumValueColumnWidth = 104;
    private const double ValueLabelGap = 8;

    /// <summary>Least space between two time labels, and between two value labels stacked in the value column.</summary>
    private const double TickLabelGap = 6;
    private const double ValueLabelSpacing = 2;
    private const double LineThickness = 1.5;
    private const double SecondaryLineThickness = 1;

    private static readonly RenderOptions AliasedFills = new() { EdgeMode = EdgeMode.Aliased };

    private readonly HistoryVertices _vertices = new();
    private readonly HistoryVertices _secondaryVertices = new();
    private StreamGeometry? _secondaryLine;
    private StreamGeometry? _line;
    private StreamGeometry? _area;
    private StreamGeometry? _band;
    private IReadOnlyList<TimeTick> _ticks = [];
    private double _scaleMaximum = 1;
    private bool _dataDirty = true;
    private Size _builtFor;
    private GraphCursor? _subscribedCursor;

    // Brushes, pens and label texts are built when their inputs change, never per frame: a redraw for a pointer move
    // allocates nothing, and a new sample allocates only the geometry and labels of the new data.
    private bool _resourcesDirty = true;
    private bool _labelsDirty = true;
    private IBrush? _lineBrush;
    private IBrush? _areaBrush;
    private IBrush? _bandBrush;
    private IPen? _linePen;
    private IPen? _secondaryPen;
    private IPen? _nowPen;
    private IPen? _gridPen;
    private IPen? _dashedPen;
    private IPen? _axisPen;
    private IPen? _cursorPen;
    private IBrush? _markerFill;
    private IPen? _markerPen;
    private StreamGeometry? _markerHead;
    private bool _overMarker;
    private IReadOnlyList<DecadeBand> _decades = [];
    private FormattedText[] _tickTexts = [];
    private FormattedText? _topLabel;
    private FormattedText? _middleLabel;
    private FormattedText? _bottomLabel;
    private FormattedText? _cursorText;
    private int _cursorTextIndex = -1;
    private readonly List<Rect> _drawnLabels = [];

    private double _labelledMinimum = double.NaN;
    private double _valueColumnWidth = MinimumValueColumnWidth;
    private TimeAxis? _ticksAxis;
    private double _ticksWidth = double.NaN;
    private double _ticksFontSize = double.NaN;

    static TimeGraph()
    {
        AffectsRender<TimeGraph>(MetricColorProperty, SecondaryColorProperty, ShowBandProperty, GridDivisionsProperty,
            ShowValueLabelsProperty, ShowTickLabelsProperty, ValueFormatProperty, AxisFormatProperty, AxisBrushProperty, GridBrushProperty,
            DecadeBrushProperty, LabelBrushProperty, AccentBrushProperty, FontFamilyProperty, FontSizeProperty,
            MarkersProperty);
    }

    public IHistoryReader? History
    {
        get => GetValue(HistoryProperty);
        set => SetValue(HistoryProperty, value);
    }

    public SensorId? Sensor
    {
        get => GetValue(SensorProperty);
        set => SetValue(SensorProperty, value);
    }

    public SensorId? SecondarySensor
    {
        get => GetValue(SecondarySensorProperty);
        set => SetValue(SecondarySensorProperty, value);
    }

    public Color SecondaryColor
    {
        get => GetValue(SecondaryColorProperty);
        set => SetValue(SecondaryColorProperty, value);
    }

    public DateTimeOffset Now
    {
        get => GetValue(NowProperty);
        set => SetValue(NowProperty, value);
    }

    public TimeAxis Axis
    {
        get => GetValue(AxisProperty);
        set => SetValue(AxisProperty, value);
    }

    public Color MetricColor
    {
        get => GetValue(MetricColorProperty);
        set => SetValue(MetricColorProperty, value);
    }

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool ShowBand
    {
        get => GetValue(ShowBandProperty);
        set => SetValue(ShowBandProperty, value);
    }

    public int GridDivisions
    {
        get => GetValue(GridDivisionsProperty);
        set => SetValue(GridDivisionsProperty, value);
    }

    public bool ShowValueLabels
    {
        get => GetValue(ShowValueLabelsProperty);
        set => SetValue(ShowValueLabelsProperty, value);
    }

    public bool ShowTickLabels
    {
        get => GetValue(ShowTickLabelsProperty);
        set => SetValue(ShowTickLabelsProperty, value);
    }

    public Func<double, string>? ValueFormat
    {
        get => GetValue(ValueFormatProperty);
        set => SetValue(ValueFormatProperty, value);
    }

    public Func<double, string>? AxisFormat
    {
        get => GetValue(AxisFormatProperty);
        set => SetValue(AxisFormatProperty, value);
    }

    public Func<double, double>? ScaleCeiling
    {
        get => GetValue(ScaleCeilingProperty);
        set => SetValue(ScaleCeilingProperty, value);
    }

    /// <summary>The shared hover cursor; graphs bound to one instance show one cursor.</summary>
    public GraphCursor? CursorModel
    {
        get => GetValue(CursorModelProperty);
        set => SetValue(CursorModelProperty, value);
    }

    public IBrush? AxisBrush
    {
        get => GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? DecadeBrush
    {
        get => GetValue(DecadeBrushProperty);
        set => SetValue(DecadeBrushProperty, value);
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

    public IBrush? CursorBrush
    {
        get => GetValue(CursorBrushProperty);
        set => SetValue(CursorBrushProperty, value);
    }

    public IBrush? CursorLabelBackground
    {
        get => GetValue(CursorLabelBackgroundProperty);
        set => SetValue(CursorLabelBackgroundProperty, value);
    }

    public IBrush? CursorLabelForeground
    {
        get => GetValue(CursorLabelForegroundProperty);
        set => SetValue(CursorLabelForegroundProperty, value);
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

    public IReadOnlyList<GraphMarker>? Markers
    {
        get => GetValue(MarkersProperty);
        set => SetValue(MarkersProperty, value);
    }

    public IBrush? MarkerBrush
    {
        get => GetValue(MarkerBrushProperty);
        set => SetValue(MarkerBrushProperty, value);
    }

    public ICommand? MarkerCommand
    {
        get => GetValue(MarkerCommandProperty);
        set => SetValue(MarkerCommandProperty, value);
    }

    /// <summary>How often the data was reloaded; lets tests prove that pointer moves do not reload.</summary>
    internal int ReloadCount { get; private set; }

    /// <summary>The plot area inside the control (without tick and value labels).</summary>
    internal Rect PlotRect
    {
        get
        {
            var width = Math.Max(0, Bounds.Width - (ShowValueLabels ? _valueColumnWidth : 0));
            var height = Math.Max(0, Bounds.Height - (ShowTickLabels ? TickRowHeight : 0));
            return new Rect(0, 0, width, height);
        }
    }

    /// <summary>The vertices of the main line.</summary>
    internal HistoryVertices Vertices => _vertices;

    /// <summary>The main line sampled once per pixel column, for page tests that assert per column.</summary>
    internal PixelColumns Columns => new(_vertices, (int)Math.Floor(PlotRect.Width));

    /// <summary>The vertices of <see cref="SecondarySensor"/>'s line; empty without one.</summary>
    internal HistoryVertices SecondaryVertices => _secondaryVertices;

    /// <summary>How often tick and value labels were rebuilt; tests prove pointer moves and same-scale samples do not.</summary>
    internal int LabelBuildCount { get; private set; }

    /// <summary>Width of the value-label column (gap included), for tests.</summary>
    internal double ValueColumnWidth => _valueColumnWidth;

    /// <summary>Where the last frame drew its tick and value labels (control coordinates), for layout tests.</summary>
    internal IReadOnlyList<Rect> DrawnLabels => _drawnLabels;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        var property = change.Property;
        if (property == HistoryProperty || property == SensorProperty || property == SecondarySensorProperty ||
            property == NowProperty || property == ScaleCeilingProperty ||
            property == AxisProperty || property == MinimumProperty || property == MaximumProperty)
        {
            _dataDirty = true;
            InvalidateVisual();
        }
        else if (property == MetricColorProperty || property == SecondaryColorProperty ||
            property == AxisBrushProperty || property == GridBrushProperty ||
            property == AccentBrushProperty || property == CursorBrushProperty || property == MarkerBrushProperty)
        {
            _resourcesDirty = true;
            _labelsDirty = true;
        }
        else if (property == LabelBrushProperty || property == FontFamilyProperty || property == FontSizeProperty ||
            property == ValueFormatProperty || property == AxisFormatProperty ||
            property == CursorLabelForegroundProperty)
        {
            _labelsDirty = true;
            InvalidateVisual();
        }
        else if (property == CursorModelProperty && VisualRoot is not null)
        {
            Subscribe(change.GetNewValue<GraphCursor?>());
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(CursorModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The cursor model outlives the view; unsubscribing keeps it from holding detached graphs alive.
        Subscribe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var plot = PlotRect;
        var position = e.GetPosition(this);
        SetOverMarker(MarkerCommand is not null && MarkerAt(plot, position) is not null);
        if (plot.Width <= 0 || !plot.Contains(position))
        {
            CursorModel?.Clear();
            return;
        }

        CursorModel?.MoveTo(position.X / plot.Width);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetOverMarker(false);
        CursorModel?.Clear();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (MarkerCommand is not { } command || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            MarkerAt(PlotRect, e.GetPosition(this)) is not { } marker || !command.CanExecute(marker.Id))
        {
            return;
        }

        command.Execute(marker.Id);
        e.Handled = true;
    }

    /// <summary>The marker whose head is under a point of the control, or null.</summary>
    internal GraphMarker? MarkerAt(Rect plot, Point position) =>
        GraphMarkers.HitTest(Markers, Axis, Now, plot.Width, position.X - plot.Left, position.Y - plot.Top);

    private void SetOverMarker(bool over)
    {
        if (over == _overMarker)
        {
            return;
        }

        _overMarker = over;
        Cursor = over ? new Cursor(StandardCursorType.Hand) : null;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 300 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 120 : availableSize.Height);

    public override void Render(DrawingContext context)
    {
        using var measure = PerfCounters.Start(PerfCounter.TimeGraphRender);
        var plot = PlotRect;
        if (plot.Width < 2 || plot.Height < 2)
        {
            return;
        }

        if (_dataDirty || _builtFor != plot.Size)
        {
            Rebuild(plot);
        }

        if (_resourcesDirty)
        {
            BuildResources();
        }

        if (_labelsDirty)
        {
            BuildLabels();
            // Value labels wider than the mockup's column ("64.0 GiB", "160.00 Mbit/s") widen it, so they never
            // overflow; the plot is laid out once more for the new width (labels change only with the scale).
            if (ShowValueLabels && FitValueColumn())
            {
                plot = PlotRect;
                Rebuild(plot);
                if (_labelsDirty)
                {
                    BuildLabels();
                }
            }
        }

        DrawBackground(context, plot);
        // The band and the area are faint fills (16 % and 7 % of the metric colour) with one vertex per pixel column:
        // anti-aliasing their edges is invisible at that opacity but was most of the graph's drawing time on the CPU
        // renderer (about 2.3 of 4.1 ms for a 950 × 430 CPU graph). The line keeps its anti-aliasing.
        using (context.PushRenderOptions(AliasedFills))
        {
            if (ShowBand && _band is not null)
            {
                context.DrawGeometry(_bandBrush, null, _band);
            }

            if (_area is not null)
            {
                context.DrawGeometry(_areaBrush, null, _area);
            }
        }

        if (_secondaryLine is not null)
        {
            context.DrawGeometry(null, _secondaryPen, _secondaryLine);
        }

        if (_line is not null)
        {
            context.DrawGeometry(null, _linePen, _line);
        }

        // "now" marker in the accent colour along the right edge.
        if (_nowPen is not null)
        {
            context.DrawLine(_nowPen, new Point(plot.Right - 0.5, plot.Top), new Point(plot.Right - 0.5, plot.Bottom));
        }

        DrawMarkers(context, plot);

        _drawnLabels.Clear();
        if (ShowTickLabels)
        {
            DrawTickLabels(context, plot);
        }

        if (ShowValueLabels)
        {
            DrawValueLabels(context, plot);
        }

        DrawCursor(context, plot);
    }

    private void Rebuild(Rect plot)
    {
        using var measure = PerfCounters.Start(PerfCounter.TimeGraphReload);
        _dataDirty = false;
        _builtFor = plot.Size;
        ReloadCount++;

        // Before the first sample there is no "now" to measure ages from (and default minus a day does not exist).
        if (History is { } history && Sensor is { } sensor && Now != default)
        {
            _vertices.Load(history, sensor, Axis, Now, plot.Width);
        }
        else
        {
            _vertices.Clear();
        }

        if (History is { } secondaryHistory && SecondarySensor is { } secondary && Now != default)
        {
            _secondaryVertices.Load(secondaryHistory, secondary, Axis, Now, plot.Width);
        }
        else
        {
            _secondaryVertices.Clear();
        }

        var peak = _vertices.Peak;
        if (!double.IsNaN(_secondaryVertices.Peak))
        {
            peak = double.IsNaN(peak) ? _secondaryVertices.Peak : Math.Max(peak, _secondaryVertices.Peak);
        }

        var scaleMaximum = !double.IsNaN(Maximum) ? Maximum
            : ScaleCeiling is { } ceiling ? ceiling(peak)
            : GraphScale.NiceCeiling(peak);
        if (scaleMaximum <= Minimum)
        {
            scaleMaximum = Minimum + 1;
        }

        if (!scaleMaximum.Equals(_scaleMaximum) || !Minimum.Equals(_labelledMinimum))
        {
            _scaleMaximum = scaleMaximum;
            _labelledMinimum = Minimum;
            _labelsDirty = true;
        }

        // Ticks depend only on the width, the axis and the font: a new sample keeps them (and their label texts).
        if (!ReferenceEquals(Axis, _ticksAxis) || !plot.Width.Equals(_ticksWidth) || !FontSize.Equals(_ticksFontSize))
        {
            _ticksAxis = Axis;
            _ticksWidth = plot.Width;
            _ticksFontSize = FontSize;
            _ticks = Axis.GetTicks(plot.Width, FontSize * 0.6);
            _decades = Axis.GetDecadeBands();
            _labelsDirty = true;
        }

        _cursorText = null;
        BuildGeometry(plot);
    }

    private void BuildResources()
    {
        _resourcesDirty = false;
        var color = MetricColor;
        var line = new ImmutableSolidColorBrush(color);
        _lineBrush = line;
        _areaBrush = new ImmutableSolidColorBrush(color, 0.07);
        _bandBrush = new ImmutableSolidColorBrush(color, 0.16);
        // Bevel joins: at 1.5 px they look the same as round ones, and stroke ~20 % faster with a vertex per column.
        _linePen = new ImmutablePen(line, LineThickness, lineJoin: PenLineJoin.Bevel);
        _secondaryPen = new ImmutablePen(new ImmutableSolidColorBrush(SecondaryColor), SecondaryLineThickness,
            lineJoin: PenLineJoin.Bevel);
        _nowPen = AccentBrush is { } accent ? new ImmutablePen(accent.ToImmutable()) : null;
        _gridPen = GridBrush is { } grid ? new ImmutablePen(grid.ToImmutable()) : null;
        _axisPen = AxisBrush is { } axis ? new ImmutablePen(axis.ToImmutable()) : null;
        _dashedPen = AxisBrush is { } dashed
            ? new ImmutablePen(dashed.ToImmutable(), 1, new ImmutableDashStyle([3, 3], 0))
            : null;
        _cursorPen = CursorBrush is { } cursor ? new ImmutablePen(cursor.ToImmutable()) : null;
        if (MarkerBrush is { } marker)
        {
            var markerColor = marker is ISolidColorBrush solid ? solid.Color : Colors.Orange;
            _markerFill = marker.ToImmutable();
            _markerPen = new ImmutablePen(new ImmutableSolidColorBrush(markerColor, 0.45), 1,
                new ImmutableDashStyle([2, 2], 0));
        }
        else
        {
            _markerFill = null;
            _markerPen = null;
        }
    }

    /// <summary>Sizes the value-label column to the widest label; returns whether the width changed.</summary>
    private bool FitValueColumn()
    {
        var widest = Math.Max(_topLabel?.Width ?? 0, Math.Max(_middleLabel?.Width ?? 0, _bottomLabel?.Width ?? 0));
        var width = Math.Clamp(Math.Ceiling(ValueLabelGap + widest), MinimumValueColumnWidth, MaximumValueColumnWidth);
        if (width.Equals(_valueColumnWidth))
        {
            return false;
        }

        _valueColumnWidth = width;
        return true;
    }

    /// <summary>Tick and value labels; rebuilt when the ticks, the scale, fonts, brushes or formats change.</summary>
    private void BuildLabels()
    {
        _labelsDirty = false;
        LabelBuildCount++;
        if (_tickTexts.Length != _ticks.Count)
        {
            _tickTexts = new FormattedText[_ticks.Count];
        }

        for (var i = 0; i < _ticks.Count; i++)
        {
            _tickTexts[i] = CreateText(_ticks[i].Label, _ticks[i].IsNow ? AccentBrush : LabelBrush);
        }

        var format = AxisFormat ?? ValueFormat;
        _topLabel = CreateText(FormatValue(_scaleMaximum, format), LabelBrush);
        _middleLabel = CreateText(FormatValue((Minimum + _scaleMaximum) / 2, format), LabelBrush);
        _bottomLabel = CreateText(FormatValue(Minimum, format), LabelBrush);
        _cursorText = null;
    }

    private void BuildGeometry(Rect plot)
    {
        _line = _area = _band = _secondaryLine = null;
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        var band = new StreamGeometry();
        bool any;
        using (var lineContext = line.Open())
        using (var areaContext = area.Open())
        using (var bandContext = band.Open())
        {
            any = AddRuns(_vertices, plot, lineContext, areaContext, bandContext);
        }

        if (any)
        {
            _line = line;
            _area = area;
            _band = band;
        }

        if (_secondaryVertices.Count > 0)
        {
            var secondary = new StreamGeometry();
            using (var secondaryContext = secondary.Open())
            {
                any = AddRuns(_secondaryVertices, plot, secondaryContext, null, null);
            }

            _secondaryLine = any ? secondary : null;
        }
    }

    /// <summary>
    /// One figure per run of vertices with data: the line through their averages, the area below it and the min–max
    /// band. A gap vertex ends a run, so gaps stay gaps. A run of one vertex is drawn across its group's width, or it
    /// would be invisible. Returns whether anything was drawn.
    /// </summary>
    private bool AddRuns(HistoryVertices vertices, Rect plot, StreamGeometryContext line, StreamGeometryContext? area,
        StreamGeometryContext? band)
    {
        var count = vertices.Count;
        var xs = vertices.X;
        var average = vertices.Average;
        var min = vertices.Min;
        var max = vertices.Max;
        var bottom = plot.Bottom;
        var scaleMinimum = Minimum;
        var scaleMaximum = _scaleMaximum;
        double Y(double value) => bottom - GraphScale.Normalize(value, scaleMinimum, scaleMaximum) * plot.Height;

        var any = false;
        var i = 0;
        while (i < count)
        {
            if (double.IsNaN(average[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < count && !double.IsNaN(average[i]))
            {
                i++;
            }

            var end = i - 1;
            any = true;
            if (start == end)
            {
                // A lone vertex: a short level line over its group, and the band as a rectangle.
                var (left, right) = SingleExtent(vertices[start], plot);
                var y = Y(average[start]);
                line.BeginFigure(new Point(left, y), false);
                line.LineTo(new Point(right, y));
                line.EndFigure(false);
                area?.BeginFigure(new Point(left, bottom), true);
                area?.LineTo(new Point(left, y));
                area?.LineTo(new Point(right, y));
                area?.LineTo(new Point(right, bottom));
                area?.EndFigure(true);
                band?.BeginFigure(new Point(left, Y(max[start])), true);
                band?.LineTo(new Point(right, Y(max[start])));
                band?.LineTo(new Point(right, Y(min[start])));
                band?.LineTo(new Point(left, Y(min[start])));
                band?.EndFigure(true);
                continue;
            }

            var first = new Point(plot.Left + xs[start] * plot.Width, Y(average[start]));
            line.BeginFigure(first, false);
            area?.BeginFigure(new Point(first.X, bottom), true);
            area?.LineTo(first);
            for (var v = start + 1; v <= end; v++)
            {
                var point = new Point(plot.Left + xs[v] * plot.Width, Y(average[v]));
                line.LineTo(point);
                area?.LineTo(point);
            }

            line.EndFigure(false);
            area?.LineTo(new Point(plot.Left + xs[end] * plot.Width, bottom));
            area?.EndFigure(true);

            if (band is not null)
            {
                band.BeginFigure(new Point(first.X, Y(max[start])), true);
                for (var v = start + 1; v <= end; v++)
                {
                    band.LineTo(new Point(plot.Left + xs[v] * plot.Width, Y(max[v])));
                }

                for (var v = end; v >= start; v--)
                {
                    band.LineTo(new Point(plot.Left + xs[v] * plot.Width, Y(min[v])));
                }

                band.EndFigure(true);
            }
        }

        return any;
    }

    /// <summary>Left and right edge of a lone vertex's group, at least 2 px wide and inside the plot.</summary>
    private (double Left, double Right) SingleExtent(GraphVertex vertex, Rect plot)
    {
        var oldestAge = (Now - vertex.Start).TotalSeconds;
        var newestAge = Math.Max(0, (Now - vertex.Start - vertex.Length).TotalSeconds);
        var center = plot.Left + vertex.X * plot.Width;
        var left = Math.Min(plot.Left + Axis.ToX(oldestAge) * plot.Width, center - 1);
        var right = Math.Max(plot.Left + Axis.ToX(newestAge) * plot.Width, center + 1);
        return (Math.Max(plot.Left, left), Math.Min(plot.Right, right));
    }

    private void DrawBackground(DrawingContext context, Rect plot)
    {
        if (DecadeBrush is { } decade)
        {
            for (var i = 0; i < _decades.Count; i++)
            {
                var band = _decades[i];
                context.FillRectangle(decade,
                    new Rect(plot.Left + band.Left * plot.Width, plot.Top, (band.Right - band.Left) * plot.Width,
                        plot.Height));
            }
        }

        if (_gridPen is not null && GridDivisions > 1)
        {
            for (var i = 1; i < GridDivisions; i++)
            {
                var y = Math.Round(plot.Top + plot.Height * i / GridDivisions) + 0.5;
                context.DrawLine(_gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            }
        }

        if (_dashedPen is not null)
        {
            for (var i = 0; i < _ticks.Count; i++)
            {
                var tick = _ticks[i];
                if (tick.X <= 0 || tick.X >= 1)
                {
                    continue;
                }

                var x = Math.Round(plot.Left + tick.X * plot.Width) + 0.5;
                context.DrawLine(_dashedPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            }
        }

        if (_axisPen is not null)
        {
            context.DrawLine(_axisPen, new Point(plot.Left + 0.5, plot.Top), new Point(plot.Left + 0.5, plot.Bottom));
            context.DrawLine(_axisPen, new Point(plot.Left, plot.Bottom - 0.5), new Point(plot.Right, plot.Bottom - 0.5));
        }
    }

    /// <summary>
    /// Markers: a dashed line over the plot and a small head at the top (what a click hits). The head geometry is built
    /// once; drawing moves it with a transform, so a frame allocates nothing.
    /// </summary>
    private void DrawMarkers(DrawingContext context, Rect plot)
    {
        if (Markers is not { Count: > 0 } markers || _markerFill is null || _markerPen is null || Now == default)
        {
            return;
        }

        _markerHead ??= CreateMarkerHead();
        var drawn = 0;
        var lastX = double.NaN;
        for (var i = 0; i < markers.Count; i++)
        {
            if (GraphMarkers.XOf(markers[i], Axis, Now) is not { } position)
            {
                continue;
            }

            // A burst of incidents (an editor that hangs every few seconds) would paint a solid wall: markers closer
            // than a head's width share one mark. The head still opens the nearest incident; the list has them all.
            var x = Math.Round(plot.Left + position * plot.Width) + 0.5;
            if (Math.Abs(x - lastX) < GraphMarkers.MinimumSpacing)
            {
                continue;
            }

            lastX = x;
            drawn++;
            context.DrawLine(_markerPen, new Point(x, plot.Top + 6), new Point(x, plot.Bottom));
            using (context.PushTransform(Matrix.CreateTranslation(x, plot.Top)))
            {
                context.DrawGeometry(_markerFill, null, _markerHead);
            }
        }

        DrawnMarkerCount = drawn;
    }

    /// <summary>How many marks the last render drew (after merging close ones); for tests.</summary>
    internal int DrawnMarkerCount { get; private set; }

    /// <summary>A downward triangle 9 px wide and 7 px high, its tip at (0, 7).</summary>
    private static StreamGeometry CreateMarkerHead()
    {
        var head = new StreamGeometry();
        using var geometry = head.Open();
        geometry.BeginFigure(new Point(-4.5, 0), true);
        geometry.LineTo(new Point(4.5, 0));
        geometry.LineTo(new Point(0, 7));
        geometry.EndFigure(true);
        return head;
    }

    /// <summary>
    /// The time labels under the plot. "now" is placed first; every other label is skipped when it would touch one
    /// already placed or leave the control, so a narrow graph shows fewer labels instead of a smear ("24 hnow").
    /// </summary>
    private void DrawTickLabels(DrawingContext context, Rect plot)
    {
        var first = _drawnLabels.Count;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < _ticks.Count && i < _tickTexts.Length; i++)
            {
                var tick = _ticks[i];
                if (tick.IsNow != (pass == 0))
                {
                    continue;
                }

                var text = _tickTexts[i];
                var x = plot.Left + tick.X * plot.Width;
                x = tick.Anchor switch
                {
                    TickAnchor.Start => x,
                    TickAnchor.End => x - text.Width,
                    _ => x - text.Width / 2,
                };
                var rect = new Rect(x, plot.Bottom + 5, text.Width, text.Height);
                if (rect.Left < 0 || rect.Right > Bounds.Width || Collides(rect.Inflate(new Thickness(TickLabelGap, 0)), first))
                {
                    continue;
                }

                context.DrawText(text, rect.Position);
                _drawnLabels.Add(rect);
            }
        }
    }

    private bool Collides(Rect rect, int first)
    {
        for (var i = first; i < _drawnLabels.Count; i++)
        {
            if (_drawnLabels[i].Intersects(rect))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Top, middle and bottom value labels. A plot too low for three drops the middle one, too low for two keeps only
    /// the top (the scale), so labels never sit on top of each other in a small card.
    /// </summary>
    private void DrawValueLabels(DrawingContext context, Rect plot)
    {
        if (_topLabel is null || _middleLabel is null || _bottomLabel is null)
        {
            return;
        }

        var x = plot.Right + ValueLabelGap;
        var height = _topLabel.Height;
        DrawValueLabel(context, _topLabel, new Point(x, plot.Top));
        if (plot.Height >= 2 * height + ValueLabelSpacing)
        {
            DrawValueLabel(context, _bottomLabel, new Point(x, plot.Bottom - _bottomLabel.Height));
        }

        if (plot.Height >= 3 * height + 2 * ValueLabelSpacing)
        {
            DrawValueLabel(context, _middleLabel, new Point(x, plot.Top + (plot.Height - _middleLabel.Height) / 2));
        }
    }

    private void DrawValueLabel(DrawingContext context, FormattedText text, Point position)
    {
        context.DrawText(text, position);
        _drawnLabels.Add(new Rect(position, new Size(text.Width, text.Height)));
    }

    private void DrawCursor(DrawingContext context, Rect plot)
    {
        if (Now == default || CursorModel?.X is not { } cursorX || _cursorPen is null)
        {
            return;
        }

        // The cursor snaps to the nearest vertex: the value shown is the one drawn there, at the time it stands for.
        var index = _vertices.IndexAt(cursorX);
        var snapped = index >= 0 ? _vertices.X[index] : cursorX;
        var x = Math.Round(plot.Left + snapped * plot.Width) + 0.5;
        context.DrawLine(_cursorPen, new Point(x, plot.Top), new Point(x, plot.Bottom));

        var value = index >= 0 ? _vertices.Average[index] : double.NaN;
        if (!double.IsNaN(value))
        {
            var y = plot.Bottom - GraphScale.Normalize(value, Minimum, _scaleMaximum) * plot.Height;
            context.DrawEllipse(_lineBrush, null, new Point(x, y), 3, 3);
        }

        // The label is rebuilt only when the cursor reaches another vertex or the data was reloaded.
        if (_cursorText is null || index != _cursorTextIndex)
        {
            var time = index >= 0 ? _vertices[index].Time : Now - Axis.ToAge(cursorX);
            var text = ValueFormatter.FormatClock(time) + "  " + FormatValue(value, ValueFormat);
            if (_secondaryVertices.Count > 0)
            {
                var other = _secondaryVertices.IndexAt(snapped);
                text += "  ·  " +
                    FormatValue(other >= 0 ? _secondaryVertices.Average[other] : double.NaN, ValueFormat);
            }

            _cursorText = CreateText(text, CursorLabelForeground);
            _cursorTextIndex = index;
        }

        var label = _cursorText;
        var boxWidth = label.Width + 12;
        var boxLeft = x + 6 + boxWidth > plot.Right ? x - 6 - boxWidth : x + 6;
        var box = new Rect(boxLeft, plot.Top + 4, boxWidth, label.Height + 6);
        context.DrawRectangle(CursorLabelBackground, _axisPen, box, 2, 2);
        context.DrawText(label, new Point(box.Left + 6, box.Top + 3));
    }

    private static string FormatValue(double value, Func<double, string>? format)
    {
        if (double.IsNaN(value))
        {
            return SensorFormatter.NotAvailable;
        }

        return format?.Invoke(value) ?? value.ToString("0.#", CultureInfo.InvariantCulture);
    }

    private FormattedText CreateText(string text, IBrush? brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily), FontSize, brush);

    private void Subscribe(GraphCursor? cursor)
    {
        if (ReferenceEquals(cursor, _subscribedCursor))
        {
            return;
        }

        if (_subscribedCursor is not null)
        {
            _subscribedCursor.Changed -= OnCursorChanged;
        }

        _subscribedCursor = cursor;
        if (cursor is not null)
        {
            cursor.Changed += OnCursorChanged;
        }
    }

    private void OnCursorChanged() => InvalidateVisual();
}
