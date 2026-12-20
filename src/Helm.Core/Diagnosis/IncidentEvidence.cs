using Helm.Core.Sensors;

namespace Helm.Core.Diagnosis;

/// <summary>The frames of the incident window, oldest first, copied out of the recorder's ring.</summary>
/// <param name="Catalog">Describes every frame's values.</param>
/// <param name="Values">Frame-major: frame <c>f</c>'s value of sensor <c>s</c> is <c>Values[f * Sensors + s]</c>.</param>
/// <param name="Times">UTC ticks of each frame.</param>
/// <param name="Frames">Number of frames.</param>
/// <param name="Sensors">Values per frame.</param>
internal sealed record IncidentWindow(SensorCatalog Catalog, double[] Values, long[] Times, int Frames, int Sensors)
{
    public static IncidentWindow Empty { get; } = new(SensorCatalog.Empty, [], [], 0, 0);

    /// <summary>Time from the first to the last frame.</summary>
    public TimeSpan Span => Frames < 2 ? TimeSpan.Zero : TimeSpan.FromTicks(Times[Frames - 1] - Times[0]);

    public double this[int frame, int sensor] => Values[(frame * Sensors) + sensor];
}

/// <summary>
/// Turns the window before a trigger into readable evidence (spec section 12): which sensors deviated most from their
/// own recent normal, and how much tasks were stalled. States facts with values; never names a cause.
/// </summary>
internal static class IncidentEvidence
{
    /// <summary>At most this many deviating sensors are listed.</summary>
    public const int MaxDeviations = 5;

    /// <summary>A sensor counts as deviating from this many spreads (z-score) away from its normal.</summary>
    public const double MinimumZ = 3;

    /// <summary>Pressure is mentioned for other incidents when it reached this share of time, in percent.</summary>
    public const double NotablePressurePercent = 5;

    /// <summary>The same role (for example per-core load) appears at most this often, so one cause does not fill the list.</summary>
    private const int MaxPerRole = 2;

    /// <summary>
    /// Sensors whose value in the last third of the window deviated most from the first two thirds, by z-score,
    /// phrased with values: "Disk 4 active time rose to 100.0 % (normal 3.0 %)".
    /// </summary>
    public static List<string> Deviations(IncidentWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var lines = new List<string>();
        var baseline = Math.Max(3, window.Frames * 2 / 3);
        if (window.Frames - baseline < 1)
        {
            return lines;
        }

        var candidates = new List<(double Z, SensorDescriptor Sensor, double Value, double Mean)>();
        var sensors = window.Catalog.Sensors;
        for (var s = 0; s < window.Sensors && s < sensors.Count; s++)
        {
            var sensor = sensors[s];
            if (sensor.Kind is SensorKind.Pressure or SensorKind.Energy or SensorKind.Duration)
            {
                // Pressure has its own line; energy counters and uptimes grow by design.
                continue;
            }

            double sum = 0, squares = 0;
            var count = 0;
            for (var f = 0; f < baseline; f++)
            {
                var v = window[f, s];
                if (double.IsFinite(v))
                {
                    sum += v;
                    squares += v * v;
                    count++;
                }
            }

            if (count < 3)
            {
                continue;
            }

            var mean = sum / count;
            var spread = Math.Max(Math.Sqrt(Math.Max(0, (squares / count) - (mean * mean))), MinimumSpread(sensor.Kind, mean));
            var extreme = double.NaN;
            for (var f = baseline; f < window.Frames; f++)
            {
                var v = window[f, s];
                if (double.IsFinite(v) && (double.IsNaN(extreme) || Math.Abs(v - mean) > Math.Abs(extreme - mean)))
                {
                    extreme = v;
                }
            }

            var z = (extreme - mean) / spread;
            if (double.IsFinite(z) && Math.Abs(z) >= MinimumZ)
            {
                candidates.Add((z, sensor, extreme, mean));
            }
        }

        candidates.Sort(static (a, b) => Math.Abs(b.Z).CompareTo(Math.Abs(a.Z)));
        var perRole = new Dictionary<SensorRole, int>();
        foreach (var (_, sensor, value, mean) in candidates)
        {
            if (lines.Count == MaxDeviations)
            {
                break;
            }

            if (sensor.Role != SensorRole.None)
            {
                var seen = perRole.GetValueOrDefault(sensor.Role);
                if (seen >= MaxPerRole)
                {
                    continue;
                }

                perRole[sensor.Role] = seen + 1;
            }

            lines.Add($"{Subject(window.Catalog, sensor)} {(value > mean ? "rose" : "fell")} to " +
                $"{Format(value, sensor)} (normal {Format(mean, sensor)}).");
        }

        return lines;
    }

    /// <summary>
    /// Stall pressure in the last third of the window, one line per pressure sensor that reached
    /// <see cref="NotablePressurePercent"/> (or every one with <paramref name="always"/>).
    /// </summary>
    public static List<string> Pressure(IncidentWindow window, bool always)
    {
        ArgumentNullException.ThrowIfNull(window);
        var lines = new List<string>();
        if (window.Frames == 0)
        {
            return lines;
        }

        var from = window.Frames - Math.Max(1, window.Frames / 3);
        var sensors = window.Catalog.Sensors;
        for (var s = 0; s < window.Sensors && s < sensors.Count; s++)
        {
            var sensor = sensors[s];
            if (sensor.Kind != SensorKind.Pressure)
            {
                continue;
            }

            var peak = double.NaN;
            for (var f = from; f < window.Frames; f++)
            {
                var v = window[f, s];
                if (double.IsFinite(v) && (double.IsNaN(peak) || v > peak))
                {
                    peak = v;
                }
            }

            if (double.IsFinite(peak) && (always || peak >= NotablePressurePercent))
            {
                lines.Add($"{Subject(window.Catalog, sensor)} reached {Format(peak, sensor)} of the time.");
            }
        }

        return lines;
    }

    /// <summary>"Disk 4 active time": the component's name and the sensor's name.</summary>
    public static string Subject(SensorCatalog catalog, SensorDescriptor sensor)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sensor);
        var name = sensor.Name;
        if (!catalog.TryGetComponent(sensor.Component, out var component) || component.Name.Length == 0)
        {
            return name;
        }

        if (name.StartsWith(component.Name, StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        // "Active time" → "active time", but "GPU load" and "C2 residency" keep their capitals.
        if (name.Length > 1 && char.IsUpper(name[0]) && char.IsLower(name[1]))
        {
            name = char.ToLowerInvariant(name[0]) + name[1..];
        }

        return component.Name + " " + name;
    }

    /// <summary>
    /// The smallest spread that counts, so a sensor that was perfectly flat does not stand out for a tiny change:
    /// a few units of its kind, or 5 % of its normal value, whichever is larger.
    /// </summary>
    public static double MinimumSpread(SensorKind kind, double mean)
    {
        var absolute = kind switch
        {
            SensorKind.Utilization or SensorKind.Level or SensorKind.FanControl or SensorKind.Pressure => 2,
            SensorKind.Temperature => 2,
            SensorKind.Clock => 100e6,
            SensorKind.Power => 2,
            SensorKind.Voltage => 0.05,
            SensorKind.Current => 0.2,
            SensorKind.FanSpeed => 100,
            SensorKind.Data => 64.0 * 1024 * 1024,
            SensorKind.DataRate => 1024.0 * 1024,
            SensorKind.Rate => 10,
            _ => 1,
        };
        return Math.Max(absolute, Math.Abs(mean) * 0.05);
    }

    /// <summary>Durations in incident sentences: <see cref="SensorFormatter.FormatDuration"/>.</summary>
    public static string FormatDuration(TimeSpan duration) => SensorFormatter.FormatDuration(duration);

    private static string Format(double value, SensorDescriptor sensor) =>
        SensorFormatter.Format(new SensorValue(value), sensor);
}
