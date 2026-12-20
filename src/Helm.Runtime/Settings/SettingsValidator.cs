using Helm.Core.Sensors;

namespace Helm.Runtime.Settings;

/// <summary>
/// Checks every setting against its allowed range. The one place that knows the limits: the settings file loader and
/// <see cref="IHelmSession.ApplySettings"/> both use it, so a hand-edited file and the UI get the same messages.
/// </summary>
public static class SettingsValidator
{
    /// <summary>Shortest sampling and process interval; the engine cannot tick faster (<see cref="SensorEngine.MinimumInterval"/>).</summary>
    public const int MinimumIntervalMilliseconds = 50;

    /// <summary>Longest interval. Longer would make rates and the "now" edge of every graph meaningless.</summary>
    public const int MaximumIntervalMilliseconds = 3_600_000;

    /// <summary>The settings file format this version of HELM reads and writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Returns one message per invalid value, prefixed with its TOML path; empty when all are valid.</summary>
    public static IReadOnlyList<string> Validate(HelmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<string>();
        if (settings.Version is < 1 or > CurrentVersion)
        {
            errors.Add(Message("version", string.Create(CultureInfo.InvariantCulture,
                $"{settings.Version} is not supported; this HELM reads version 1 to {CurrentVersion}.")));
        }

        if (Require(errors, settings.Collection, "collection") is { } collection)
        {
            ValidateCollection(collection, errors);
        }

        if (Require(errors, settings.Modules, "modules") is { } modules &&
            Require(errors, modules.Enabled, "modules.enabled") is { } enabled)
        {
            foreach (var id in enabled.Keys)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    errors.Add(Message("modules.enabled", "contains an empty module id."));
                }
            }
        }

        if (Require(errors, settings.History, "history") is { } history)
        {
            ValidateHistory(history, errors);
        }

        if (Require(errors, settings.Display, "display") is { } display)
        {
            ValidateDisplay(display, errors);
        }

        if (Require(errors, settings.Alerts, "alerts") is { } alerts)
        {
            ValidateAlerts(alerts, errors);
        }

        if (Require(errors, settings.Diagnosis, "diagnosis") is { } diagnosis)
        {
            Defined(errors, diagnosis.Tracing, "diagnosis.tracing");
            Range(errors, diagnosis.HangThresholdMilliseconds, MinimumIntervalMilliseconds, 600_000,
                "diagnosis.hang_threshold_milliseconds");
            Range(errors, diagnosis.IncidentWindowSeconds, 1, 3600, "diagnosis.incident_window_seconds");
        }

        // Updates is optional for older settings files; validate non-null when present.
        settings.Updates ??= new UpdateSettings();

        return errors;
    }

    /// <summary>True for <c>#RRGGBB</c> with hexadecimal digits.</summary>
    public static bool IsColor(string? value)
    {
        if (value is not { Length: 7 } || value[0] != '#')
        {
            return false;
        }

        foreach (var c in value.AsSpan(1))
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Parses an alert rule's sensor text: a sensor id (<c>cpu/utilization</c>), or <c>role:</c> followed by a
    /// <see cref="SensorRole"/> name (<c>role:GpuTemperature</c>, case-insensitive).
    /// </summary>
    /// <param name="text">The rule's sensor text.</param>
    /// <param name="sensor">The sensor id, when the text is not a role.</param>
    /// <param name="role">The role, or <see cref="SensorRole.None"/> when the text is a sensor id.</param>
    /// <returns>False when the text is empty or names an unknown role.</returns>
    public static bool TryParseSensorReference(string? text, out SensorId sensor, out SensorRole role)
    {
        sensor = default;
        role = SensorRole.None;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        const string RolePrefix = "role:";
        if (text.StartsWith(RolePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var name = text.AsSpan(RolePrefix.Length).Trim();
            // Names only: Enum.TryParse also accepts numbers and flag lists, which a reader of the file cannot check.
            return name.Length > 0 && char.IsAsciiLetter(name[0]) && !name.Contains(',') &&
                Enum.TryParse(name, ignoreCase: true, out role) && role != SensorRole.None && Enum.IsDefined(role);
        }

        sensor = new SensorId(text.Trim());
        return true;
    }

    private static void ValidateCollection(CollectionSettings collection, List<string> errors)
    {
        Defined(errors, collection.RunMode, "collection.run_mode");
        Interval(errors, collection.FastIntervalMilliseconds, "collection.fast_interval_milliseconds");
        Interval(errors, collection.SlowIntervalMilliseconds, "collection.slow_interval_milliseconds");
        Interval(errors, collection.ProcessIntervalMilliseconds, "collection.process_interval_milliseconds");
        Interval(errors, collection.BackgroundProcessIntervalMilliseconds,
            "collection.background_process_interval_milliseconds");
        Range(errors, collection.PerProcessHistoryThresholdPercent, 0, 100,
            "collection.per_process_history_threshold_percent");
        Range(errors, collection.PerProcessHistoryTopN, 0, 1000, "collection.per_process_history_top_n");
        Range(errors, collection.CpuBudgetPercent, 0, 100 * 1024, "collection.cpu_budget_percent");
        Range(errors, collection.MemoryBudgetMegabytes, 0, 1_048_576, "collection.memory_budget_megabytes");
        Interval(errors, collection.NetworkActivityIntervalMilliseconds,
            "collection.network_activity_interval_milliseconds");
    }

    private static void ValidateHistory(HistorySettings history, List<string> errors)
    {
        ReadOnlySpan<(int Resolution, int Buckets)> tiers =
        [
            (history.Tier0ResolutionSeconds, history.Tier0Buckets),
            (history.Tier1ResolutionSeconds, history.Tier1Buckets),
            (history.Tier2ResolutionSeconds, history.Tier2Buckets),
        ];
        for (var i = 0; i < tiers.Length; i++)
        {
            var prefix = string.Create(CultureInfo.InvariantCulture, $"history.tier{i}");
            Range(errors, tiers[i].Resolution, 1, 86_400, prefix + "_resolution_seconds");
            Range(errors, tiers[i].Buckets, 1, 1_000_000, prefix + "_buckets");
            if (i > 0 && tiers[i - 1].Resolution > 0 && tiers[i].Resolution <= tiers[i - 1].Resolution)
            {
                errors.Add(Message(prefix + "_resolution_seconds",
                    "must be coarser than the previous tier (tiers go from fine to coarse)."));
            }
        }

        Range(errors, history.MaxDiskMegabytes, 1, 1_048_576, "history.max_disk_megabytes");
        Range(errors, history.ProcessHistoryMegabytes, 1, 1_048_576, "history.process_history_megabytes");
        if (history.Directory is null)
        {
            errors.Add(Message("history.directory", "is missing."));
        }
        else if (history.Directory.Length > 0 &&
                 (history.Directory.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                  !Path.IsPathFullyQualified(history.Directory)))
        {
            errors.Add(Message("history.directory", "must be empty (the default location) or a full path."));
        }
    }

    private static void ValidateDisplay(DisplaySettings display, List<string> errors)
    {
        Range(errors, display.TimeAxisKneeSeconds, 0.1, 86_400, "display.time_axis_knee_seconds");
        Range(errors, display.TimeAxisSpanHours, 0.01, 24 * 366, "display.time_axis_span_hours");
        if (double.IsFinite(display.TimeAxisKneeSeconds) && double.IsFinite(display.TimeAxisSpanHours) &&
            display.TimeAxisKneeSeconds >= display.TimeAxisSpanHours * 3600)
        {
            errors.Add(Message("display.time_axis_knee_seconds", "must be shorter than the time axis span."));
        }

        if (!IsColor(display.Accent))
        {
            errors.Add(Message("display.accent", $"'{display.Accent}' is not a colour of the form #RRGGBB."));
        }

        if (Require(errors, display.MetricColors, "display.metric_colors") is { } colors)
        {
            foreach (var (metric, color) in colors)
            {
                if (!IsColor(color))
                {
                    errors.Add(Message("display.metric_colors." + metric,
                        $"'{color}' is not a colour of the form #RRGGBB."));
                }
            }
        }

        Defined(errors, display.Density, "display.density");
        Defined(errors, display.NetworkUnit, "display.network_unit");
        Defined(errors, display.TemperatureUnit, "display.temperature_unit");
        Require(errors, display.OverviewTiles, "display.overview_tiles");
        Require(errors, display.ProcessColumns, "display.process_columns");
        if (Require(errors, display.HistorySensors, "display.history_sensors") is { } historySensors)
        {
            for (var i = 0; i < historySensors.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(historySensors[i]))
                {
                    errors.Add(Message(string.Create(CultureInfo.InvariantCulture, $"display.history_sensors[{i}]"),
                        "is empty."));
                }
            }
        }

        if (display.HistorySpan is null || !DisplaySettings.HistorySpans.Contains(display.HistorySpan))
        {
            errors.Add(Message("display.history_span",
                $"'{display.HistorySpan}' is not one of {string.Join(", ", DisplaySettings.HistorySpans)}."));
        }

        if (display.Renderer is null || !DisplaySettings.Renderers.Contains(display.Renderer))
        {
            errors.Add(Message("display.renderer",
                $"'{display.Renderer}' is not one of {string.Join(", ", DisplaySettings.Renderers)}."));
        }
    }

    private static void ValidateAlerts(AlertSettings alerts, List<string> errors)
    {
        if (Require(errors, alerts.Rules, "alerts.rules") is not { } rules)
        {
            return;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rules.Count; i++)
        {
            var path = string.Create(CultureInfo.InvariantCulture, $"alerts.rules[{i}]");
            var rule = rules[i];
            if (rule is null)
            {
                errors.Add(Message(path, "is missing."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(rule.Id))
            {
                errors.Add(Message(path + ".id", "is required."));
            }
            else if (!ids.Add(rule.Id))
            {
                errors.Add(Message(path + ".id", $"'{rule.Id}' is used by another rule."));
            }

            if (rule.Name is null)
            {
                errors.Add(Message(path + ".name", "is missing."));
            }

            if (!TryParseSensorReference(rule.Sensor, out _, out _))
            {
                errors.Add(Message(path + ".sensor",
                    $"'{rule.Sensor}' is neither a sensor id nor 'role:' followed by a known sensor role."));
            }

            Defined(errors, rule.Condition, path + ".condition");
            if (!double.IsFinite(rule.Threshold))
            {
                errors.Add(Message(path + ".threshold", "must be a finite number."));
            }

            Range(errors, rule.DurationSeconds, 0, 86_400, path + ".duration_seconds");
            Defined(errors, rule.Severity, path + ".severity");
        }
    }

    private static T? Require<T>(List<string> errors, T? value, string path)
        where T : class
    {
        if (value is null)
        {
            errors.Add(Message(path, "is missing."));
        }

        return value;
    }

    private static void Interval(List<string> errors, int milliseconds, string path) =>
        Range(errors, milliseconds, MinimumIntervalMilliseconds, MaximumIntervalMilliseconds, path);

    private static void Range(List<string> errors, int value, int min, int max, string path)
    {
        if (value < min || value > max)
        {
            errors.Add(Message(path, string.Create(CultureInfo.InvariantCulture, $"{value} is outside {min} to {max}.")));
        }
    }

    private static void Range(List<string> errors, double value, double min, double max, string path)
    {
        if (!double.IsFinite(value) || value < min || value > max)
        {
            errors.Add(Message(path, string.Create(CultureInfo.InvariantCulture, $"{value} is outside {min} to {max}.")));
        }
    }

    private static void Defined<TEnum>(List<string> errors, TEnum value, string path)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            errors.Add(Message(path, $"'{value}' is not one of {string.Join(", ", Enum.GetNames<TEnum>())}."));
        }
    }

    private static string Message(string path, string text) => path + ": " + text;
}
