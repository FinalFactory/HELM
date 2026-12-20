using Helm.Core.Platform;

namespace Helm.Runtime;

/// <summary>How <see cref="LocalSession.Start"/> sets up the in-process collector.</summary>
public sealed class LocalSessionOptions
{
    /// <summary>
    /// Settings file. Null uses <see cref="Settings.SettingsStore.DefaultPath"/>, except with <see cref="InMemory"/>,
    /// where null means no settings file at all: defaults, and applied settings are kept in memory only.
    /// </summary>
    public string? SettingsPath { get; init; }

    /// <summary>
    /// History file. Null uses the settings' history directory, or <see cref="HelmPaths.DefaultHistoryPath"/> when that
    /// is empty. Ignored with <see cref="InMemory"/>.
    /// </summary>
    public string? HistoryPath { get; init; }

    /// <summary>Keeps history in memory and touches no file except an explicit <see cref="SettingsPath"/> (tests, tools).</summary>
    public bool InMemory { get; init; }

    /// <summary>Creates the platform services; null uses <c>HelmPlatform.CreateServices()</c>. The session owns the result.</summary>
    public Func<PlatformServices>? Services { get; init; }

    /// <summary>Whether a window is visible at start (fast sampling); see <see cref="IHelmSession.SetInteractive"/>.</summary>
    public bool Interactive { get; init; } = true;

    /// <summary>
    /// Enforce the collector budget (<see cref="Settings.CollectionSettings.CpuBudgetPercent"/>,
    /// <see cref="Settings.CollectionSettings.MemoryBudgetMegabytes"/>) with a <see cref="BudgetGovernor"/>: background
    /// sampling slows down while over the CPU budget, and both are reported in the diagnostics. For the collector
    /// process; an app samples in-process only while its window exists, and its CPU includes the UI.
    /// </summary>
    public bool EnforceBudget { get; init; }
}
