using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// The fields of the form sections. Each field names its TOML path exactly as <see cref="SettingsValidator"/> does, so
/// errors land next to it. Costs follow spec section 11 ("every setting shows its cost where it has one").
/// </summary>
internal static class SettingsForms
{
    /// <summary>Overview vitals tiles this version can show, in the default order (labels as the tiles show them).</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> OverviewTiles =
        [("cpu", "CPU"), ("memory", "MEMORY"), ("gpu", "GPU"), ("network", "NETWORK"), ("disk", "DISK")];

    /// <summary>
    /// Process list columns with the keys and chooser names of <see cref="ViewModels.ProcessColumns"/> ("Memory
    /// (private)", "I/O read bytes/s"), in the chooser's section order.
    /// </summary>
    public static IReadOnlyList<(string Key, string Label)> ProcessColumnChoices { get; } =
        [.. ViewModels.ProcessColumns.All.Select(static c => (ViewModels.ProcessColumns.Key(c), ViewModels.ProcessColumns.DisplayName(c)))];

    /// <summary>The chooser section of a process column key ("Memory"), null for an unknown key.</summary>
    public static string? ProcessColumnSection(string key) => ViewModels.ProcessColumns.TryParse(key, out var column)
        ? ViewModels.ProcessColumns.SectionTitle(ViewModels.ProcessColumns.Spec(column).Section)
        : null;

    public static FormSectionViewModel Collection() => new(
        "",
        [
            new SettingGroupViewModel("Run mode",
            [
                ChoiceField.Create("collection.run_mode", "Collector runs",
                    "With the window only, from login, or always as a system service. A separate collector keeps " +
                    "history while the window is closed.",
                    static s => s.Collection.RunMode, static (s, v) => s.Collection.RunMode = v,
                    (RunMode.WithUi, "With the window"), (RunMode.WithSession, "From login"),
                    (RunMode.AlwaysOn, "Always on")).WithRestart(),
            ]),
            new SettingGroupViewModel("Sampling",
            [
                NumberField.Whole("collection.fast_interval_milliseconds", "Interval while visible",
                    "How often sensors are read while a window shows them.",
                    static s => s.Collection.FastIntervalMilliseconds,
                    static (s, v) => s.Collection.FastIntervalMilliseconds = v, "ms"),
                NumberField.Whole("collection.slow_interval_milliseconds", "Interval in the background",
                    "How often sensors are read while no window is visible.",
                    static s => s.Collection.SlowIntervalMilliseconds,
                    static (s, v) => s.Collection.SlowIntervalMilliseconds = v, "ms"),
                NumberField.Whole("collection.process_interval_milliseconds", "Process list interval",
                    "How often the process list is read while a view shows it.",
                    static s => s.Collection.ProcessIntervalMilliseconds,
                    static (s, v) => s.Collection.ProcessIntervalMilliseconds = v, "ms").WithCost("reading all processes is the most expensive call"),
                NumberField.Whole("collection.background_process_interval_milliseconds", "Background process interval",
                    "How often processes are read for per-process history while no view shows them.",
                    static s => s.Collection.BackgroundProcessIntervalMilliseconds,
                    static (s, v) => s.Collection.BackgroundProcessIntervalMilliseconds = v, "ms").WithCost("~25 ms CPU per read on Windows with ~750 processes"),
            ]),
            new SettingGroupViewModel("Per-process history",
            [
                new ToggleField("collection.per_process_history", "Keep per-process history",
                    "Stores the busiest processes in the background, so a past spike can be traced to a process.",
                    static s => s.Collection.PerProcessHistory, static (s, v) => s.Collection.PerProcessHistory = v),
                NumberField.Fractional("collection.per_process_history_threshold_percent", "Threshold",
                    "A process is kept when its CPU share of the machine is above this.",
                    static s => s.Collection.PerProcessHistoryThresholdPercent,
                    static (s, v) => s.Collection.PerProcessHistoryThresholdPercent = v, "%"),
                NumberField.Whole("collection.per_process_history_top_n", "At most",
                    "Processes kept per sample.",
                    static s => s.Collection.PerProcessHistoryTopN,
                    static (s, v) => s.Collection.PerProcessHistoryTopN = v, "processes"),
            ]),
            new SettingGroupViewModel("Network activity",
            [
                new ToggleField("collection.network_activity", "Record network activity",
                    "Keeps which applications talk to which remote endpoints, and their traffic where the platform " +
                    "measures it (Analyze → Network activity). Off: only connections open now are listed.",
                    static s => s.Collection.NetworkActivity, static (s, v) => s.Collection.NetworkActivity = v)
                    .WithCost("a socket list per scan; up to 8 MiB traffic file and 1 MiB connection log on disk"),
                NumberField.Whole("collection.network_activity_interval_milliseconds", "Scan interval",
                    "How often connections are listed while no window is open; every 2 s while one is (or this, " +
                    "when shorter). Connections that open and close between two scans are not seen.",
                    static s => s.Collection.NetworkActivityIntervalMilliseconds,
                    static (s, v) => s.Collection.NetworkActivityIntervalMilliseconds = v, "ms"),
            ]),
            new SettingGroupViewModel("Collector budget",
            [
                NumberField.Fractional("collection.cpu_budget_percent", "CPU budget",
                    "Average share of one core; above it the collector slows its own sampling and says so.",
                    static s => s.Collection.CpuBudgetPercent, static (s, v) => s.Collection.CpuBudgetPercent = v,
                    "% of one core"),
                NumberField.Whole("collection.memory_budget_megabytes", "Memory budget",
                    "Private memory of the collector.",
                    static s => s.Collection.MemoryBudgetMegabytes,
                    static (s, v) => s.Collection.MemoryBudgetMegabytes = v, "MiB"),
            ]),
        ]);

    public static FormSectionViewModel History() => new(
        "History settings take effect at the next start; the history then starts over with the new layout.",
        [
            new SettingGroupViewModel("Storage",
            [
                new ToggleField("history.enabled", "Keep history",
                    "Stores every sensor in tiers (fine and recent to coarse and old) in one fixed-size file.",
                    static s => s.History.Enabled, static (s, v) => s.History.Enabled = v).WithRestart(chip: false),
                NumberField.Whole("history.max_disk_megabytes", "File size",
                    "The file never grows past this; about 40 KiB per sensor at the default tiers.",
                    static s => s.History.MaxDiskMegabytes, static (s, v) => s.History.MaxDiskMegabytes = v, "MiB").WithRestart(chip: false).WithCost("disk space, reserved up front"),
                NumberField.Whole("history.process_history_megabytes", "Process history size",
                    "The per-process history file next to it; 8 MiB keeps about 140 applications.",
                    static s => s.History.ProcessHistoryMegabytes,
                    static (s, v) => s.History.ProcessHistoryMegabytes = v, "MiB").WithRestart(chip: false).WithCost("disk space, reserved up front"),
                new TextField("history.directory", "Location",
                    "Folder of the history file; empty uses the default next to the settings file.",
                    static s => s.History.Directory, static (s, v) => s.History.Directory = v, "default location").WithRestart(chip: false),
            ]),
            new SettingGroupViewModel("Tiers",
            [
                Tier("history.tier0_resolution_seconds", "Tier 0 resolution", static s => s.History.Tier0ResolutionSeconds,
                    static (s, v) => s.History.Tier0ResolutionSeconds = v, "s", static s => s.History.Tier0Buckets),
                Buckets("history.tier0_buckets", "Tier 0 buckets", static s => s.History.Tier0Buckets,
                    static (s, v) => s.History.Tier0Buckets = v, static s => s.History.Tier0ResolutionSeconds),
                Tier("history.tier1_resolution_seconds", "Tier 1 resolution", static s => s.History.Tier1ResolutionSeconds,
                    static (s, v) => s.History.Tier1ResolutionSeconds = v, "s", static s => s.History.Tier1Buckets),
                Buckets("history.tier1_buckets", "Tier 1 buckets", static s => s.History.Tier1Buckets,
                    static (s, v) => s.History.Tier1Buckets = v, static s => s.History.Tier1ResolutionSeconds),
                Tier("history.tier2_resolution_seconds", "Tier 2 resolution", static s => s.History.Tier2ResolutionSeconds,
                    static (s, v) => s.History.Tier2ResolutionSeconds = v, "s", static s => s.History.Tier2Buckets),
                Buckets("history.tier2_buckets", "Tier 2 buckets", static s => s.History.Tier2Buckets,
                    static (s, v) => s.History.Tier2Buckets = v, static s => s.History.Tier2ResolutionSeconds),
            ]),
        ]);

    public static FormSectionViewModel Display() => new(
        "",
        [
            new SettingGroupViewModel("Units",
            [
                ChoiceField.Create("display.network_unit", "Network rates", null,
                    static s => s.Display.NetworkUnit, static (s, v) => s.Display.NetworkUnit = v,
                    (NetworkUnit.BitsPerSecond, "bit/s"), (NetworkUnit.BytesPerSecond, "byte/s")),
                ChoiceField.Create("display.temperature_unit", "Temperatures", null,
                    static s => s.Display.TemperatureUnit, static (s, v) => s.Display.TemperatureUnit = v,
                    (TemperatureUnit.Celsius, "°C"), (TemperatureUnit.Fahrenheit, "°F")),
            ]),
            new SettingGroupViewModel("Time axis",
            [
                ChoiceField.Create("display.logarithmic_time_by_default", "Graphs start in",
                    "Each graph can still be switched with its Log | Linear toggle.",
                    static s => s.Display.LogarithmicTimeByDefault ? TimeScale.Logarithmic : TimeScale.Linear,
                    static (s, v) => s.Display.LogarithmicTimeByDefault = v == TimeScale.Logarithmic,
                    (TimeScale.Logarithmic, "Log"), (TimeScale.Linear, "Linear")),
                NumberField.Fractional("display.time_axis_knee_seconds", "Knee",
                    "Ages up to about this stay close to linear; older data is compressed to the left.",
                    static s => s.Display.TimeAxisKneeSeconds, static (s, v) => s.Display.TimeAxisKneeSeconds = v, "s"),
                NumberField.Fractional("display.time_axis_span_hours", "Span",
                    "How far back the graphs reach.",
                    static s => s.Display.TimeAxisSpanHours, static (s, v) => s.Display.TimeAxisSpanHours = v, "h"),
            ]),
            new SettingGroupViewModel("Look",
            [
                new ColorField("display.accent", "Accent",
                    "Selection, focus and the \"now\" marker. Metric colours stay fixed so they keep their meaning.",
                    static s => s.Display.Accent, static (s, v) => s.Display.Accent = v),
                ChoiceField.Create("display.density", "Density", "Compact fits more rows into lists.",
                    static s => s.Display.Density, static (s, v) => s.Display.Density = v,
                    (Density.Comfortable, "Comfortable"), (Density.Compact, "Compact")),
                ChoiceField.Create("display.renderer", "Renderer",
                    "How the window is drawn. CPU keeps the graphics card asleep; GPU uses hardware acceleration. " +
                    "Applies on Windows; Linux and macOS use the platform's default for now. The HELM_RENDERER " +
                    "environment variable overrides it.",
                    static s => string.Equals(s.Display.Renderer, "gpu", StringComparison.OrdinalIgnoreCase)
                        ? RendererChoice.Gpu
                        : RendererChoice.Cpu,
                    static (s, v) => s.Display.Renderer = v == RendererChoice.Gpu ? "gpu" : "cpu",
                    (RendererChoice.Cpu, "CPU"), (RendererChoice.Gpu, "GPU"))
                    .WithRestart(app: true).WithCost("GPU: about 100 MB more memory (graphics driver)"),
            ]),
            new SettingGroupViewModel("Overview and processes",
            [
                new OrderedListField("display.overview_tiles", "Overview tiles", "Which vitals the Overview shows, in order.",
                    static s => s.Display.OverviewTiles, static (s, v) => s.Display.OverviewTiles = v, OverviewTiles),
                new OrderedListField("display.process_columns", "Process columns", "Columns of the process list, in order.",
                    static s => s.Display.ProcessColumns, static (s, v) => s.Display.ProcessColumns = v, ProcessColumnChoices,
                    ProcessColumnSection),
                new ToggleField("display.group_processes", "Group by application",
                    "Processes of the same program share one row with a count.",
                    static s => s.Display.GroupProcesses, static (s, v) => s.Display.GroupProcesses = v),
            ]),
        ]);

    public static FormSectionViewModel Diagnosis() => new(
        "",
        [
            new SettingGroupViewModel("Stall diagnosis",
            [
                ChoiceField.Create("diagnosis.tracing", "Tracing",
                    "Records what threads wait on into a ring buffer, analysed only when something was slow.",
                    static s => s.Diagnosis.Tracing, static (s, v) => s.Diagnosis.Tracing = v,
                    (TracingMode.Off, "Off"), (TracingMode.OnDemand, "On demand"),
                    (TracingMode.AlwaysOnRingBuffer, "Always on")).WithCost("always on: about 1–3 % CPU"),
                NumberField.Whole("diagnosis.hang_threshold_milliseconds", "Hang threshold",
                    "A window that does not answer for this long becomes an incident.",
                    static s => s.Diagnosis.HangThresholdMilliseconds,
                    static (s, v) => s.Diagnosis.HangThresholdMilliseconds = v, "ms"),
                NumberField.Whole("diagnosis.incident_window_seconds", "Incident window",
                    "How much data before a trigger an incident keeps.",
                    static s => s.Diagnosis.IncidentWindowSeconds,
                    static (s, v) => s.Diagnosis.IncidentWindowSeconds = v, "s"),
            ]),
        ]);

    /// <summary>The global switches of Settings → Alerts.</summary>
    public static IReadOnlyList<SettingField> AlertSwitches() =>
    [
        new ToggleField("alerts.enabled", "Evaluate alert rules", null,
            static s => s.Alerts.Enabled, static (s, v) => s.Alerts.Enabled = v),
        new ToggleField("alerts.desktop_notifications", "Desktop notifications",
            "Not built yet: alerts show in the status bar and as a notice in the window.",
            static s => s.Alerts.DesktopNotifications, static (s, v) => s.Alerts.DesktopNotifications = v),
    ];

    private static NumberField Tier(string path, string label, Func<HelmSettings, int> get, Action<HelmSettings, int> set,
        string unit, Func<HelmSettings, int> buckets) =>
        NumberField.Whole(path, label, null, get, set, unit, s => FieldHints.TierSpan(get(s), buckets(s)))
            .WithRestart(chip: false);

    private static NumberField Buckets(string path, string label, Func<HelmSettings, int> get,
        Action<HelmSettings, int> set, Func<HelmSettings, int> resolution) =>
        NumberField.Whole(path, label, null, get, set, "buckets", s => FieldHints.TierSpan(resolution(s), get(s)))
            .WithRestart(chip: false);

    /// <param name="field">The field.</param>
    /// <param name="chip">Mark the row; false in sections whose note already says that all of it needs a restart.</param>
    /// <param name="app">The app has to restart (not a separate collector): see <see cref="SettingField.RestartsApp"/>.</param>
    private static T WithRestart<T>(this T field, bool chip = true, bool app = false)
        where T : SettingField
    {
        field.RequiresRestart = true;
        field.ShowsRestartChip = chip;
        field.RestartsApp = app;
        return field;
    }

    private static T WithCost<T>(this T field, string cost)
        where T : SettingField
    {
        field.Cost = cost;
        return field;
    }

    private enum TimeScale
    {
        Logarithmic,
        Linear,
    }

    private enum RendererChoice
    {
        Cpu,
        Gpu,
    }
}
