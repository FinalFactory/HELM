using Helm.App.Formatting;
using Helm.Runtime.Settings;

namespace Helm.App.Graphs;

public enum TimeAxisMode
{
    /// <summary>Non-linear: recent data wide, old data compressed (spec section 5).</summary>
    Logarithmic,

    Linear,
}

/// <summary>How a tick label sits relative to its position.</summary>
public enum TickAnchor
{
    /// <summary>The label starts at the tick (the left edge of the graph).</summary>
    Start,

    Center,

    /// <summary>The label ends at the tick ("now" at the right edge).</summary>
    End,
}

/// <param name="Age">Age of the tick.</param>
/// <param name="X">Position, 0 = left edge (oldest), 1 = right edge (now).</param>
/// <param name="Label">Text below the tick.</param>
/// <param name="Anchor">Label alignment.</param>
public readonly record struct TimeTick(TimeSpan Age, double X, string Label, TickAnchor Anchor)
{
    public bool IsNow => Age == TimeSpan.Zero;
}

/// <summary>A faint vertical band marking one decade of age, so the log compression stays visible.</summary>
/// <param name="Left">Left edge (older end), 0–1.</param>
/// <param name="Right">Right edge (younger end), 0–1.</param>
public readonly record struct DecadeBand(double Left, double Right);

/// <summary>
/// Maps ages (seconds before now) to horizontal positions and back. Pure math, no UI types: graphs, hit testing and
/// tests share it. Logarithmic mode follows spec section 5:
/// <c>x = 1 − ln(1 + t/t0) / ln(1 + T/t0)</c> with knee <c>t0</c> and span <c>T</c>; 1 is now, 0 is the oldest age.
/// </summary>
public sealed class TimeAxis
{
    /// <summary>The fixed ages the spec puts ticks at, most important first (later ones yield when space is short).</summary>
    private static readonly TimeSpan[] LogTickAges =
    [
        TimeSpan.FromHours(1),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromHours(6),
        TimeSpan.FromSeconds(10),
    ];

    private static readonly TimeSpan[] LinearSteps =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(6),
        TimeSpan.FromHours(12), TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(7),
    ];

    private readonly double _spanSeconds;
    private readonly double _kneeSeconds;
    private readonly double _logDenominator;

    public TimeAxis(TimeSpan span, TimeSpan knee, TimeAxisMode mode)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(span, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(knee, TimeSpan.Zero);
        Span = span;
        Knee = knee;
        Mode = mode;
        _spanSeconds = span.TotalSeconds;
        _kneeSeconds = knee.TotalSeconds;
        _logDenominator = Math.Log(1 + _spanSeconds / _kneeSeconds);
    }

    /// <summary>The spec defaults: 24 h span, 30 s knee, logarithmic.</summary>
    public static TimeAxis Default { get; } =
        new(TimeSpan.FromHours(24), TimeSpan.FromSeconds(30), TimeAxisMode.Logarithmic);

    /// <summary>
    /// The axis of the display settings (knee and span, spec section 5) in the given mode: the one place that turns
    /// <see cref="DisplaySettings"/> into an axis, so every page uses the same defaults for unset values.
    /// </summary>
    public static TimeAxis FromSettings(DisplaySettings display, bool logarithmic) =>
        new(SpanOf(display), KneeOf(display), logarithmic ? TimeAxisMode.Logarithmic : TimeAxisMode.Linear);

    /// <summary>The span <c>T</c> of the settings; 24 h when unset or invalid.</summary>
    public static TimeSpan SpanOf(DisplaySettings display)
    {
        ArgumentNullException.ThrowIfNull(display);
        return display.TimeAxisSpanHours > 0 && double.IsFinite(display.TimeAxisSpanHours)
            ? TimeSpan.FromHours(display.TimeAxisSpanHours)
            : Default.Span;
    }

    /// <summary>The knee <c>t0</c> of the settings; 30 s when unset or invalid.</summary>
    public static TimeSpan KneeOf(DisplaySettings display)
    {
        ArgumentNullException.ThrowIfNull(display);
        return display.TimeAxisKneeSeconds > 0 && double.IsFinite(display.TimeAxisKneeSeconds)
            ? TimeSpan.FromSeconds(display.TimeAxisKneeSeconds)
            : Default.Knee;
    }

    /// <summary>Total window <c>T</c>: the age at the left edge.</summary>
    public TimeSpan Span { get; }

    /// <summary>Knee <c>t0</c>: below it the log axis is close to linear.</summary>
    public TimeSpan Knee { get; }

    public TimeAxisMode Mode { get; }

    public TimeAxis WithMode(TimeAxisMode mode) => mode == Mode ? this : new TimeAxis(Span, Knee, mode);

    /// <summary>Position of an age in seconds; ages outside <c>[0, T]</c> are clamped.</summary>
    public double ToX(double ageSeconds)
    {
        var t = Math.Clamp(ageSeconds, 0, _spanSeconds);
        return Mode == TimeAxisMode.Linear
            ? 1 - t / _spanSeconds
            : 1 - Math.Log(1 + t / _kneeSeconds) / _logDenominator;
    }

    public double ToX(TimeSpan age) => ToX(age.TotalSeconds);

    /// <summary>Age in seconds at a position; positions outside <c>[0, 1]</c> are clamped. Inverse of <see cref="ToX(double)"/>.</summary>
    public double ToAgeSeconds(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return Mode == TimeAxisMode.Linear
            ? (1 - x) * _spanSeconds
            : _kneeSeconds * (Math.Exp((1 - x) * _logDenominator) - 1);
    }

    public TimeSpan ToAge(double x) => TimeSpan.FromSeconds(ToAgeSeconds(x));

    /// <summary>
    /// Seconds of age per unit of x at an age: the slope of <see cref="ToAgeSeconds"/>. Divided by the plot width it
    /// is the time one pixel covers there (log: <c>ln(1 + T/t0) · (t + t0)</c>, linear: <c>T</c>). Ages outside
    /// <c>[0, T]</c> are clamped.
    /// </summary>
    public double SecondsPerUnit(double ageSeconds)
    {
        var t = Math.Clamp(ageSeconds, 0, _spanSeconds);
        return Mode == TimeAxisMode.Linear ? _spanSeconds : _logDenominator * (t + _kneeSeconds);
    }

    /// <summary>
    /// Ticks for a graph <paramref name="width"/> pixels wide: the left edge (the span), "now", and the fixed ages
    /// (log) or even steps (linear) whose labels fit without overlapping, most important first. "10 s" therefore
    /// only appears when the graph is wide enough.
    /// </summary>
    /// <param name="width">Plot width in pixels.</param>
    /// <param name="characterWidth">Approximate label character width in pixels (11 px mono ≈ 6.6 px).</param>
    /// <param name="minimumGap">Free space required between two labels, in pixels.</param>
    /// <returns>Ticks ordered from left to right.</returns>
    public IReadOnlyList<TimeTick> GetTicks(double width, double characterWidth = 6.6, double minimumGap = 12)
    {
        var ticks = new List<TimeTick>
        {
            new(Span, 0, ValueFormatter.FormatAge(Span), TickAnchor.Start),
            new(TimeSpan.Zero, 1, "now", TickAnchor.End),
        };

        foreach (var age in Mode == TimeAxisMode.Logarithmic ? LogTickAges : LinearTickAges())
        {
            // Ticks too close to the left edge would only repeat it.
            if (age <= TimeSpan.Zero || age.TotalSeconds >= _spanSeconds * 0.98)
            {
                continue;
            }

            var candidate = new TimeTick(age, ToX(age), ValueFormatter.FormatAge(age), TickAnchor.Center);
            if (Fits(candidate, ticks, width, characterWidth, minimumGap))
            {
                ticks.Add(candidate);
            }
        }

        ticks.Sort(static (a, b) => a.X.CompareTo(b.X));
        return ticks;
    }

    /// <summary>
    /// Alternate decades of age (10 s–100 s, 1000 s–10 000 s, …) as bands, so the compression of the log axis is
    /// visible. Empty in linear mode, where every decade but the last would be a sliver.
    /// </summary>
    public IReadOnlyList<DecadeBand> GetDecadeBands()
    {
        if (Mode == TimeAxisMode.Linear)
        {
            return [];
        }

        var bands = new List<DecadeBand>();
        for (double younger = 10; younger < _spanSeconds; younger *= 100)
        {
            var older = Math.Min(younger * 10, _spanSeconds);
            bands.Add(new DecadeBand(ToX(older), ToX(younger)));
        }

        return bands;
    }

    private IEnumerable<TimeSpan> LinearTickAges()
    {
        // About four intervals, like the mockup's 24 h / 18 h / 12 h / 6 h / now.
        var step = Array.Find(LinearSteps, s => _spanSeconds / s.TotalSeconds <= 4.0001);
        if (step == default)
        {
            step = TimeSpan.FromSeconds(_spanSeconds / 4);
        }

        for (var age = step; age < Span; age += step)
        {
            yield return age;
        }
    }

    private static bool Fits(TimeTick candidate, List<TimeTick> placed, double width, double characterWidth,
        double minimumGap)
    {
        var (left, right) = Extent(candidate, width, characterWidth);
        if (left < 0 || right > width)
        {
            return false;
        }

        foreach (var tick in placed)
        {
            var (otherLeft, otherRight) = Extent(tick, width, characterWidth);
            if (left < otherRight + minimumGap && otherLeft < right + minimumGap)
            {
                return false;
            }
        }

        return true;
    }

    private static (double Left, double Right) Extent(TimeTick tick, double width, double characterWidth)
    {
        var labelWidth = tick.Label.Length * characterWidth;
        var x = tick.X * width;
        return tick.Anchor switch
        {
            TickAnchor.Start => (x, x + labelWidth),
            TickAnchor.End => (x - labelWidth, x),
            _ => (x - labelWidth / 2, x + labelWidth / 2),
        };
    }
}
