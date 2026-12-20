using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.History;

/// <summary>A pinned moment: its time, the value of every graph then, and the processes that were busiest then.</summary>
public sealed partial class MomentViewModel
{
    private readonly Action<MomentSlot> _unpin;

    internal MomentViewModel(MomentSlot slot, DateTimeOffset time, string timeText, string ageText,
        IReadOnlyList<MomentValueViewModel> values, IReadOnlyList<MomentProcessViewModel> processes,
        string processMessage, Action<MomentSlot> unpin)
    {
        Slot = slot;
        Time = time;
        TimeText = timeText;
        AgeText = ageText;
        Values = values;
        Processes = processes;
        ProcessMessage = processMessage;
        _unpin = unpin;
    }

    public MomentSlot Slot { get; }

    /// <summary>"A" or "B", as on the graph markers.</summary>
    public string Label => Slot == MomentSlot.A ? "A" : "B";

    public DateTimeOffset Time { get; }

    /// <summary>Wall-clock time ("14:03:12").</summary>
    public string TimeText { get; }

    /// <summary>"12 min ago".</summary>
    public string AgeText { get; }

    /// <summary>Upper-case micro label of the process list.</summary>
    public string ProcessTitle => "TOP PROCESSES AT " + TimeText;

    public IReadOnlyList<MomentValueViewModel> Values { get; }

    public IReadOnlyList<MomentProcessViewModel> Processes { get; }

    public bool HasProcesses => Processes.Count > 0;

    /// <summary>Why there is no process list (history off, or nothing recorded then); empty when there is one.</summary>
    public string ProcessMessage { get; }

    [RelayCommand]
    private void Unpin() => _unpin(Slot);
}

/// <param name="Title">Graph title.</param>
/// <param name="Brush">Metric colour of the graph.</param>
/// <param name="Text">Formatted value, a dash for a gap.</param>
public sealed record MomentValueViewModel(string Title, IBrush Brush, string Text);

/// <param name="Name">Application name.</param>
/// <param name="CpuText">CPU share of the machine.</param>
/// <param name="MemoryText">Private memory.</param>
/// <param name="CpuFraction">Bar length relative to the busiest entry.</param>
/// <param name="MemoryFraction">Bar length relative to the largest entry.</param>
public sealed record MomentProcessViewModel(string Name, string CpuText, string MemoryText, double CpuFraction,
    double MemoryFraction)
{
    /// <summary>
    /// Rows for the busiest applications of a moment (History pins, incidents), bars relative to the largest entry;
    /// unknown values are a dash and an empty bar.
    /// </summary>
    public static IReadOnlyList<MomentProcessViewModel> From(IReadOnlyList<ProcessHistoryEntry> top,
        ValueFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(top);
        ArgumentNullException.ThrowIfNull(formatter);
        double maxCpu = 0, maxMemory = 0;
        foreach (var entry in top)
        {
            maxCpu = double.IsNaN(entry.CpuPercent) ? maxCpu : Math.Max(maxCpu, entry.CpuPercent);
            maxMemory = double.IsNaN(entry.MemoryBytes) ? maxMemory : Math.Max(maxMemory, entry.MemoryBytes);
        }

        var rows = new List<MomentProcessViewModel>(top.Count);
        foreach (var e in top)
        {
            rows.Add(new MomentProcessViewModel(
                e.Name.Length > 0 ? e.Name : SensorFormatter.NotAvailable,
                formatter.Format(e.CpuPercent, SensorUnit.Percent).ToString(),
                formatter.Format(e.MemoryBytes, SensorUnit.Byte).ToString(),
                maxCpu > 0 && !double.IsNaN(e.CpuPercent) ? e.CpuPercent / maxCpu : 0,
                maxMemory > 0 && !double.IsNaN(e.MemoryBytes) ? e.MemoryBytes / maxMemory : 0));
        }

        return rows;
    }
}
