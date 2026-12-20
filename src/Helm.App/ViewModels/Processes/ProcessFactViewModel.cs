using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Processes;

/// <summary>
/// One line of the details drawer: a column's label and the selected process's value in it, formatted exactly like
/// the table cell, with the same tooltip (memory change, power estimate, why a value is missing). Updated in place.
/// </summary>
public sealed partial class ProcessFactViewModel : ObservableObject
{
    internal ProcessFactViewModel(ProcessColumn column)
    {
        Column = column;
        Label = ProcessColumns.DisplayName(column).ToUpperInvariant();
    }

    public ProcessColumn Column { get; }

    /// <summary>Upper-case label ("PEAK WORKING SET").</summary>
    public string Label { get; }

    [ObservableProperty]
    public partial string Text { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string? ToolTip { get; private set; }

    /// <summary>The value needs attention: growing memory, a suspended process.</summary>
    [ObservableProperty]
    public partial bool IsWarn { get; private set; }

    internal void Show(ProcessInfo process, ProcessSnapshot snapshot, ValueFormatter formatter,
        double packagePowerWatts, in MemoryTrendReading trend, string networkUnavailableText)
    {
        var spec = ProcessColumns.Spec(Column);
        var fields = snapshot.Fields;
        var value = ProcessColumns.Value(Column, process, snapshot, packagePowerWatts);
        var text = ProcessColumns.Text(Column, process, snapshot);
        var formatted = ProcessColumns.Format(Column, value, text, formatter, snapshot.Time);
        var warn = false;
        string? tip = spec.Note;
        switch (Column)
        {
            case ProcessColumn.MemoryTrend when (fields & ProcessFields.PrivateBytes) != 0:
            {
                var rate = ProcessColumns.TrendRate(trend.BytesPerSecond, formatter, withSign: true);
                formatted = trend.Trend switch
                {
                    ProcessTrend.Up => "↑ " + rate,
                    ProcessTrend.Down => "↓ " + rate,
                    ProcessTrend.Flat => "→ steady",
                    ProcessTrend.New => "new",
                    _ => SensorFormatter.NotAvailable,
                };
                warn = trend.Trend == ProcessTrend.Up;
                tip = ProcessColumns.TrendToolTip(trend, formatter);
                break;
            }

            case ProcessColumn.Status:
                warn = !double.IsNaN(value) && (Core.Processes.ProcessStatus)(int)value != Core.Processes.ProcessStatus.Running;
                break;
            case ProcessColumn.Network when (fields & ProcessFields.Network) == 0:
                tip = networkUnavailableText;
                break;
            case ProcessColumn.Power when (fields & ProcessFields.CpuTime) != 0:
                tip = ProcessColumns.PowerToolTip(process.CpuPercent, packagePowerWatts, formatter);
                break;
        }

        Text = formatted;
        ToolTip = tip;
        IsWarn = warn;
    }
}

/// <summary>A titled group of facts in the details drawer.</summary>
public sealed class ProcessFactSectionViewModel(string title, IReadOnlyList<ProcessFactViewModel> facts)
{
    /// <summary>Upper-case micro label.</summary>
    public string Title { get; } = title.ToUpperInvariant();

    public IReadOnlyList<ProcessFactViewModel> Facts { get; } = facts;
}
