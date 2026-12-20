using Helm.Core.Processes;

namespace Helm.Runtime;

/// <summary>
/// Which costly per-process fields the visible process columns need (<see cref="Settings.DisplaySettings.ProcessColumns"/>
/// → <see cref="IProcessSourceOptions.EnabledExpensiveFields"/> and <see cref="ProcessTracker.EnabledMetricFields"/>).
/// The column keys are the app's (<c>ProcessColumnCatalog</c>); only the columns whose field costs real time to read
/// are listed here.
/// </summary>
public static class ProcessColumnFields
{
    /// <summary>Column key → the expensive field it shows. Windows reads GUI objects with an OpenProcess per process.</summary>
    public static IReadOnlyDictionary<string, ProcessFields> ExpensiveColumns { get; } =
        new Dictionary<string, ProcessFields>(StringComparer.OrdinalIgnoreCase)
        {
            ["gdi-objects"] = ProcessFields.GuiObjects,
            ["user-objects"] = ProcessFields.GuiObjects,
        };

    /// <summary>
    /// Column key → the metric-source field it shows. Per-process GPU use costs a performance-counter query per read
    /// on Windows (thousands of engine instances), so it is read only while one of these columns is shown.
    /// Per-process network traffic is not listed: the network activity needs it in the background too.
    /// </summary>
    public static IReadOnlyDictionary<string, ProcessFields> MetricColumns { get; } =
        new Dictionary<string, ProcessFields>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpu"] = ProcessFields.Gpu,
            ["gpu-engine"] = ProcessFields.Gpu,
            ["gpu-dedicated"] = ProcessFields.Gpu,
            ["gpu-shared"] = ProcessFields.Gpu,
        };

    /// <summary>The expensive fields the given visible columns need.</summary>
    public static ProcessFields ExpensiveFieldsFor(IEnumerable<string>? columns) => FieldsFor(ExpensiveColumns, columns);

    /// <summary>The on-demand metric fields (<see cref="MetricColumns"/>) the given visible columns need.</summary>
    public static ProcessFields MetricFieldsFor(IEnumerable<string>? columns) => FieldsFor(MetricColumns, columns);

    private static ProcessFields FieldsFor(IReadOnlyDictionary<string, ProcessFields> map, IEnumerable<string>? columns)
    {
        var fields = ProcessFields.None;
        if (columns is null)
        {
            return fields;
        }

        foreach (var column in columns)
        {
            if (column is not null && map.TryGetValue(column, out var field))
            {
                fields |= field;
            }
        }

        return fields;
    }
}
