namespace Helm.Runtime.Settings;

/// <summary>Deep copy of <see cref="HelmSettings"/>. Keep in sync when a settings class gains a collection.</summary>
internal static class SettingsCloner
{
    public static HelmSettings Clone(HelmSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new HelmSettings
        {
            Version = source.Version,
            Collection = (CollectionSettings)Shallow(source.Collection),
            Modules = new ModuleSettings { Enabled = new Dictionary<string, bool>(source.Modules.Enabled) },
            History = (HistorySettings)Shallow(source.History),
            Display = CloneDisplay(source.Display),
            Alerts = new AlertSettings
            {
                Enabled = source.Alerts.Enabled,
                DesktopNotifications = source.Alerts.DesktopNotifications,
                Rules = source.Alerts.Rules.Select(static r => (AlertRule)Shallow(r)).ToList(),
            },
            Diagnosis = (DiagnosisSettings)Shallow(source.Diagnosis),
            Updates = (UpdateSettings)Shallow(source.Updates ?? new UpdateSettings()),
        };
    }

    private static DisplaySettings CloneDisplay(DisplaySettings source)
    {
        var copy = (DisplaySettings)Shallow(source);
        copy.MetricColors = new Dictionary<string, string>(source.MetricColors);
        copy.OverviewTiles = [.. source.OverviewTiles];
        copy.ProcessColumns = [.. source.ProcessColumns];
        copy.HistorySensors = [.. source.HistorySensors];
        return copy;
    }

    // Only for classes whose members are values or strings; collections are copied explicitly above.
    private static object Shallow(object source) => source switch
    {
        CollectionSettings c => new CollectionSettings
        {
            RunMode = c.RunMode,
            FastIntervalMilliseconds = c.FastIntervalMilliseconds,
            SlowIntervalMilliseconds = c.SlowIntervalMilliseconds,
            ProcessIntervalMilliseconds = c.ProcessIntervalMilliseconds,
            BackgroundProcessIntervalMilliseconds = c.BackgroundProcessIntervalMilliseconds,
            PerProcessHistory = c.PerProcessHistory,
            PerProcessHistoryThresholdPercent = c.PerProcessHistoryThresholdPercent,
            PerProcessHistoryTopN = c.PerProcessHistoryTopN,
            CpuBudgetPercent = c.CpuBudgetPercent,
            MemoryBudgetMegabytes = c.MemoryBudgetMegabytes,
            NetworkActivity = c.NetworkActivity,
            NetworkActivityIntervalMilliseconds = c.NetworkActivityIntervalMilliseconds,
        },
        HistorySettings h => new HistorySettings
        {
            Enabled = h.Enabled,
            Tier0ResolutionSeconds = h.Tier0ResolutionSeconds,
            Tier0Buckets = h.Tier0Buckets,
            Tier1ResolutionSeconds = h.Tier1ResolutionSeconds,
            Tier1Buckets = h.Tier1Buckets,
            Tier2ResolutionSeconds = h.Tier2ResolutionSeconds,
            Tier2Buckets = h.Tier2Buckets,
            MaxDiskMegabytes = h.MaxDiskMegabytes,
            Directory = h.Directory,
            ProcessHistoryMegabytes = h.ProcessHistoryMegabytes,
        },
        DisplaySettings d => new DisplaySettings
        {
            TimeAxisKneeSeconds = d.TimeAxisKneeSeconds,
            TimeAxisSpanHours = d.TimeAxisSpanHours,
            LogarithmicTimeByDefault = d.LogarithmicTimeByDefault,
            Accent = d.Accent,
            Density = d.Density,
            NetworkUnit = d.NetworkUnit,
            TemperatureUnit = d.TemperatureUnit,
            GroupProcesses = d.GroupProcesses,
            HistorySpan = d.HistorySpan,
            HistoryLogarithmic = d.HistoryLogarithmic,
            Renderer = d.Renderer,
        },
        AlertRule r => new AlertRule
        {
            Id = r.Id,
            Name = r.Name,
            Enabled = r.Enabled,
            Sensor = r.Sensor,
            Condition = r.Condition,
            Threshold = r.Threshold,
            DurationSeconds = r.DurationSeconds,
            Severity = r.Severity,
        },
        DiagnosisSettings g => new DiagnosisSettings
        {
            Tracing = g.Tracing,
            HangThresholdMilliseconds = g.HangThresholdMilliseconds,
            IncidentWindowSeconds = g.IncidentWindowSeconds,
        },
        UpdateSettings u => new UpdateSettings
        {
            CheckOnStartup = u.CheckOnStartup,
            IncludePrereleases = u.IncludePrereleases,
        },
        _ => throw new ArgumentException($"No shallow copy for {source.GetType().Name}.", nameof(source)),
    };
}
