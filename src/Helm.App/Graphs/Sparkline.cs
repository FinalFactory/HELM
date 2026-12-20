using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Helm.App.Diagnostics;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.Graphs;

/// <summary>
/// The last minute of a sensor as a line (device tiles, list rows). Reads the finest history tier when
/// <see cref="Now"/> changes and draws one vertex per bucket at the centre of its fixed time, so the line slides left
/// instead of changing shape; an optional second sensor is added point by point (disk read + write). Gaps break the
/// line. Asks for 72 × 44 at most and stretches to whatever it is given; drawing stays inside its bounds.
/// </summary>
public sealed class Sparkline : Control
{
    public static readonly StyledProperty<IHistoryReader?> HistoryProperty =
        AvaloniaProperty.Register<Sparkline, IHistoryReader?>(nameof(History));

    public static readonly StyledProperty<SensorId?> SensorProperty =
        AvaloniaProperty.Register<Sparkline, SensorId?>(nameof(Sensor));

    /// <summary>Optional sensor whose values are added to <see cref="Sensor"/>'s.</summary>
    public static readonly StyledProperty<SensorId?> SecondarySensorProperty =
        AvaloniaProperty.Register<Sparkline, SensorId?>(nameof(SecondarySensor));

    public static readonly StyledProperty<DateTimeOffset> NowProperty =
        AvaloniaProperty.Register<Sparkline, DateTimeOffset>(nameof(Now));

    public static readonly StyledProperty<TimeSpan> WindowProperty =
        AvaloniaProperty.Register<Sparkline, TimeSpan>(nameof(Window), TimeSpan.FromSeconds(60));

    public static readonly StyledProperty<Color> StrokeColorProperty =
        AvaloniaProperty.Register<Sparkline, Color>(nameof(StrokeColor), Color.FromRgb(0x4F, 0xD1, 0xE0));

    /// <summary>Fixed bottom of the scale; NaN fits the data.</summary>
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<Sparkline, double>(nameof(Minimum), double.NaN);

    /// <summary>Fixed top of the scale; NaN fits the data.</summary>
    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<Sparkline, double>(nameof(Maximum), double.NaN);

    private readonly HistoryPoint[] _primary = new HistoryPoint[128];
    private readonly HistoryPoint[] _secondary = new HistoryPoint[128];
    private readonly double[] _values = new double[128];
    private readonly double[] _ages = new double[128];
    private int _count;
    private bool _dirty = true;
    private bool _geometryDirty = true;
    private Size _builtFor;
    private StreamGeometry? _geometry;
    private IPen? _pen;

    static Sparkline()
    {
        AffectsRender<Sparkline>(StrokeColorProperty);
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

    public DateTimeOffset Now
    {
        get => GetValue(NowProperty);
        set => SetValue(NowProperty, value);
    }

    public TimeSpan Window
    {
        get => GetValue(WindowProperty);
        set => SetValue(WindowProperty, value);
    }

    public Color StrokeColor
    {
        get => GetValue(StrokeColorProperty);
        set => SetValue(StrokeColorProperty, value);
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

    /// <summary>How often the line geometry was built; redraws without new data reuse it.</summary>
    internal int GeometryBuildCount { get; private set; }

    /// <summary>Points with data after the last load, for tests.</summary>
    internal int PointCount => _count;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HistoryProperty || change.Property == SensorProperty ||
            change.Property == SecondarySensorProperty || change.Property == NowProperty ||
            change.Property == WindowProperty || change.Property == MinimumProperty ||
            change.Property == MaximumProperty)
        {
            _dirty = true;
            InvalidateVisual();
        }
        else if (change.Property == StrokeColorProperty)
        {
            _pen = null;
        }
    }

    public Sparkline()
    {
        ClipToBounds = true;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Min(72, availableSize.Width), Math.Min(44, availableSize.Height));

    public override void Render(DrawingContext context)
    {
        using var measure = PerfCounters.Start(PerfCounter.SparklineRender);
        var size = Bounds.Size;
        if (_dirty)
        {
            Load();
        }

        if (_geometryDirty || size != _builtFor)
        {
            BuildGeometry(size);
        }

        if (_geometry is null)
        {
            return;
        }

        _pen ??= new ImmutablePen(new ImmutableSolidColorBrush(StrokeColor), 1.5, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, _pen, _geometry);
    }

    /// <summary>
    /// The value range the line is scaled to: the data's range, with <paramref name="minimum"/> and
    /// <paramref name="maximum"/> (NaN = from the data) fixed where set. A flat series is drawn in the middle only
    /// when no bound is fixed; against a fixed bound it is drawn where it is, so an idle 0 B/s on a scale starting at
    /// 0 sits on the baseline like the same zeros next to a spike.
    /// </summary>
    internal static (double Low, double High) ScaleRange(ReadOnlySpan<double> values, int count, double minimum,
        double maximum)
    {
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            if (!double.IsNaN(values[i]))
            {
                low = Math.Min(low, values[i]);
                high = Math.Max(high, values[i]);
            }
        }

        var fixedLow = !double.IsNaN(minimum);
        var fixedHigh = !double.IsNaN(maximum);
        if (fixedLow)
        {
            low = minimum;
        }

        if (fixedHigh)
        {
            high = maximum;
        }

        if (high - low >= 1e-9)
        {
            return (low, high);
        }

        // Flat (or entirely beyond a fixed bound): keep the fixed bound, give the range a unit of room.
        if (fixedLow && !fixedHigh)
        {
            return (low, low + Math.Max(1, Math.Abs(low)));
        }

        if (fixedHigh && !fixedLow)
        {
            return (high - Math.Max(1, Math.Abs(high)), high);
        }

        var middle = fixedLow ? low : (high + low) / 2;
        return (middle - 1, middle + 1);
    }

    /// <summary>Builds the line once per load or size change; redraws reuse it.</summary>
    private void BuildGeometry(Size size)
    {
        _geometryDirty = false;
        GeometryBuildCount++;
        _builtFor = size;
        _geometry = null;
        if (_count < 2 || size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var (low, high) = ScaleRange(_values, _count, Minimum, Maximum);

        var window = Window.TotalSeconds;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            var open = false;
            for (var i = 0; i < _count; i++)
            {
                if (double.IsNaN(_values[i]))
                {
                    if (open)
                    {
                        g.EndFigure(false);
                        open = false;
                    }

                    continue;
                }

                // Keep the line off the very top and bottom, like the mockup (4 % margin).
                var v = Math.Clamp((_values[i] - low) / (high - low), 0.04, 0.96);
                var point = new Point((1 - _ages[i] / window) * size.Width, (1 - v) * size.Height);
                if (!open)
                {
                    g.BeginFigure(point, false);
                    open = true;
                }
                else
                {
                    g.LineTo(point);
                }
            }

            if (open)
            {
                g.EndFigure(false);
            }
        }

        _geometry = geometry;
    }

    private void Load()
    {
        _dirty = false;
        _geometryDirty = true;
        _count = 0;
        // Before the first sample there is no "now" to measure the window from.
        if (History is not { } history || Sensor is not { } sensor || Now == default)
        {
            return;
        }

        var now = Now;
        var oldest = now - Window;
        var resolution = history.Tiers.Count > 0 ? history.Tiers[0].Resolution : TimeSpan.FromSeconds(1);
        var count = history.Read(sensor, oldest, now, resolution, _primary);
        var secondaryCount = SecondarySensor is { } secondary
            ? history.Read(secondary, oldest, now, resolution, _secondary)
            : -1;

        var j = 0;
        for (var i = 0; i < count; i++)
        {
            var point = _primary[i];
            var value = point.Average;
            if (secondaryCount >= 0)
            {
                // Both sensors share bucket boundaries; a bucket missing in either is a gap, not a partial sum.
                while (j < secondaryCount && _secondary[j].Time < point.Time)
                {
                    j++;
                }

                value = j < secondaryCount && _secondary[j].Time == point.Time
                    ? value + _secondary[j].Average
                    : double.NaN;
            }

            var age = (now - point.Time - resolution / 2).TotalSeconds;
            _ages[_count] = Math.Clamp(age, 0, Window.TotalSeconds);
            _values[_count] = value;
            _count++;
        }
    }
}
