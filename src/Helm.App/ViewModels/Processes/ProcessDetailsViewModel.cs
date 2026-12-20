using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Processes;

/// <summary>
/// The details drawer of the Processes page: facts about the selected process (every column's value, in the column
/// chooser's sections, formatted like the table's cells) and a small CPU and memory graph of its application group
/// from the per-process history. Updated in place on every process sample, so the drawer keeps its controls. Fields
/// the platform does not report show a dash. UI thread only.
/// </summary>
public sealed partial class ProcessDetailsViewModel : ObservableObject
{
    private const string Separator = " · ";

    /// <summary>How far back the drawer graphs reach, and how far back history is looked for.</summary>
    internal static readonly TimeSpan GraphSpan = TimeSpan.FromHours(24);

    private readonly HistoryPoint[] _probe = new HistoryPoint[1024];
    private readonly ProcessFactViewModel?[] _facts = new ProcessFactViewModel?[ProcessColumns.Count];
    private ValueFormatter _formatter = ValueFormatter.Default;

    public ProcessDetailsViewModel()
    {
        Sections = ProcessColumns.Sections
            .Select(section => new ProcessFactSectionViewModel(ProcessColumns.SectionTitle(section),
                ProcessColumns.All
                    .Where(c => ProcessColumns.Spec(c).Section == section && !ShownApart(c))
                    .Select(c => _facts[(int)c] = new ProcessFactViewModel(c))
                    .ToArray()))
            .ToArray();
        FormatPercent = value => _formatter.Format(value, SensorUnit.Percent).ToString();
        FormatPercentAxis = value => _formatter.FormatAxis(value, SensorUnit.Percent);
        FormatMemory = value => _formatter.Format(value, SensorUnit.Byte).ToString();
    }

    /// <summary>The process shown, or null.</summary>
    [ObservableProperty]
    public partial ProcessInfo? Process { get; private set; }

    [ObservableProperty]
    public partial string Name { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>"×12" when the process belongs to a multi-process application.</summary>
    [ObservableProperty]
    public partial string GroupCountText { get; private set; } = "";

    [ObservableProperty]
    public partial string PidText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string ParentText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string UserText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string PathText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string CommandLineText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>The command line when known (the copy button copies it).</summary>
    [ObservableProperty]
    public partial bool HasCommandLine { get; private set; }

    [ObservableProperty]
    public partial string StartedText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Wall-clock time since the start, to the second ("4:12:05"), unlike the rounded "3 h ago".</summary>
    [ObservableProperty]
    public partial string RunningText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>The column facts in sections (Usage, Memory, I/O, Identity, Advanced), updated in place.</summary>
    public IReadOnlyList<ProcessFactSectionViewModel> Sections { get; }

    public string CpuText => Fact(ProcessColumn.Cpu).Text;

    public string MemoryText => Fact(ProcessColumn.Memory).Text;

    public string WorkingSetText => Fact(ProcessColumn.WorkingSet).Text;

    public string ThreadsText => Fact(ProcessColumn.Threads).Text;

    public string HandlesText => Fact(ProcessColumn.Handles).Text;

    public string IoReadText => Fact(ProcessColumn.IoRead).Text;

    public string IoWriteText => Fact(ProcessColumn.IoWrite).Text;

    /// <summary>The process is no longer in the latest list (ended).</summary>
    [ObservableProperty]
    public partial bool HasExited { get; private set; }

    /// <summary>The application group's history; replaced when another group is shown, which reloads the graphs.</summary>
    [ObservableProperty]
    public partial IHistoryReader? History { get; private set; }

    [ObservableProperty]
    public partial SensorId? CpuSensor { get; private set; }

    [ObservableProperty]
    public partial SensorId? MemorySensor { get; private set; }

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    /// <summary>Whether the per-process history has any data for this application.</summary>
    [ObservableProperty]
    public partial bool HasHistory { get; private set; }

    /// <summary>Why the graphs are empty, when they are.</summary>
    public string NoHistoryText { get; } =
        "No history for this application yet. HELM records the busiest applications at each process sample.";

    /// <summary>The cursor shared by the drawer's two graphs.</summary>
    public Graphs.GraphCursor Cursor { get; } = new();

    public Func<double, string> FormatPercent { get; }

    public Func<double, string> FormatPercentAxis { get; }

    public Func<double, string> FormatMemory { get; }

    /// <summary>Shows a process (or refreshes it with the latest sample).</summary>
    /// <param name="process">The process.</param>
    /// <param name="snapshot">The list it came from (fields, parent lookup, group size, "now").</param>
    /// <param name="formatter">Formats values per the display settings.</param>
    /// <param name="history">Per-process history.</param>
    /// <param name="tiers">The history tiers (graph resolution).</param>
    /// <param name="packagePowerWatts">CPU package power for the power estimate, or NaN.</param>
    /// <param name="trend">The process's memory trend (<see cref="ProcessTableViewModel.MemoryTrendOf"/>).</param>
    /// <param name="networkUnavailableText">Why per-process network is a dash, when it is.</param>
    public void Show(ProcessInfo process, ProcessSnapshot snapshot, ValueFormatter formatter, IProcessHistory history,
        IReadOnlyList<HistoryTier> tiers, double packagePowerWatts = double.NaN, MemoryTrendReading? trend = null,
        string? networkUnavailableText = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(formatter);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(tiers);
        _formatter = formatter;
        var fields = snapshot.Fields;
        bool Has(ProcessFields field) => (fields & field) == field;

        Process = process;
        HasExited = false;
        Name = process.Name.Length > 0 ? process.Name : SensorFormatter.NotAvailable;
        PidText = process.ProcessId.ToString(CultureInfo.InvariantCulture);
        ParentText = ProcessColumns.ParentText(process, snapshot) ?? SensorFormatter.NotAvailable;
        UserText = Text(process.UserName);
        PathText = Text(process.ExecutablePath);

        // Null when it cannot be read (other users' processes without elevation): a dash, no Copy.
        HasCommandLine = !string.IsNullOrWhiteSpace(process.CommandLine);
        CommandLineText = HasCommandLine ? process.CommandLine! : SensorFormatter.NotAvailable;

        StartedText = Has(ProcessFields.StartTime) && process.StartTimeTicks > 0
            ? Started(new DateTimeOffset(process.StartTimeTicks, TimeSpan.Zero), snapshot.Time)
            : SensorFormatter.NotAvailable;
        RunningText = ProcessColumns.Format(ProcessColumn.RunningTime,
            ProcessColumns.Value(ProcessColumn.RunningTime, process, snapshot, packagePowerWatts), null, formatter,
            snapshot.Time);
        foreach (var fact in _facts)
        {
            // Each fact announces its own change; the shortcut properties below read them.
            fact?.Show(process, snapshot, formatter, packagePowerWatts, trend ?? MemoryTrendReading.Unknown,
                networkUnavailableText ?? ProcessColumns.TrafficUnavailableText(null));
        }

        var members = 0;
        foreach (var other in snapshot.Processes)
        {
            if (other.GroupKey == process.GroupKey)
            {
                members++;
            }
        }

        GroupCountText = members > 1 ? "×" + members.ToString(CultureInfo.InvariantCulture) : "";

        if (History is not ProcessGroupHistory current || current.GroupKey != process.GroupKey)
        {
            History = new ProcessGroupHistory(history, process.GroupKey, tiers);
            CpuSensor = ProcessGroupHistory.CpuSensor;
            MemorySensor = ProcessGroupHistory.MemorySensor;
        }

        Now = snapshot.Time;
        HasHistory = ((ProcessGroupHistory)History).HasData(snapshot.Time, GraphSpan, _probe);
    }

    /// <summary>The process ended: keep its last facts, mark it, and stop offering actions.</summary>
    public void MarkExited() => HasExited = true;

    public void Clear()
    {
        Process = null;
        HasExited = false;
        History = null;
        CpuSensor = null;
        MemorySensor = null;
        HasHistory = false;
    }

    /// <summary>The fact of a column (every column but those the drawer shows apart).</summary>
    public ProcessFactViewModel Fact(ProcessColumn column) =>
        _facts[(int)column] ?? throw new ArgumentOutOfRangeException(nameof(column), column, "Shown apart.");

    /// <summary>
    /// Name, PID, parent, user, start, running time, path and command line have their own places in the drawer.
    /// </summary>
    private static bool ShownApart(ProcessColumn column) => column is ProcessColumn.Name or ProcessColumn.Pid or
        ProcessColumn.User or ProcessColumn.Path or ProcessColumn.CommandLine or ProcessColumn.Parent or
        ProcessColumn.StartTime or ProcessColumn.RunningTime;

    private static string Text(string? value) => string.IsNullOrEmpty(value) ? SensorFormatter.NotAvailable : value;

    /// <summary>"14:03:12 · 3 h ago", with the date when it was not today ("Oct 9 14:03:12 · 2 d ago").</summary>
    private static string Started(DateTimeOffset start, DateTimeOffset now)
    {
        var moment = ValueFormatter.FormatMoment(start, now);
        return now < start ? moment : moment + Separator + ValueFormatter.FormatAgo(now - start);
    }
}
