using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Diagnostics;
using Helm.App.Formatting;
using Helm.App.ViewModels.Processes;
using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels;

/// <summary>How the process list arranges processes.</summary>
public enum ProcessListMode
{
    /// <summary>One row per process.</summary>
    Flat,

    /// <summary>One row per application (<see cref="ProcessInfo.GroupKey"/>), expandable to its processes.</summary>
    Grouped,

    /// <summary>Processes under their parent (by parent pid), expandable.</summary>
    Tree,
}

/// <summary>The small status dot in front of a row: quiet unless something is notable.</summary>
public enum ProcessStatus
{
    None,

    /// <summary>Started moments ago.</summary>
    New,

    /// <summary>Uses a large share of the machine's CPU.</summary>
    HighCpu,
}

/// <summary>How a cell's text is coloured beyond its column's tone: only when the value means something.</summary>
public enum ProcessCellEmphasis
{
    Normal,

    /// <summary>A state that needs attention (a suspended or zombie process).</summary>
    Warn,

    /// <summary>Memory trend: growing.</summary>
    Up,

    /// <summary>Memory trend: shrinking.</summary>
    Down,

    /// <summary>Memory trend: steady.</summary>
    Flat,
}

/// <summary>The visible columns in order. The name column is always present and always first.</summary>
public sealed class ProcessColumnLayout
{
    private readonly ulong _mask;

    public ProcessColumnLayout(IEnumerable<ProcessColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var list = new List<ProcessColumn> { ProcessColumn.Name };
        foreach (var column in columns)
        {
            if (!list.Contains(column))
            {
                list.Add(column);
            }
        }

        Columns = list;
        foreach (var column in list)
        {
            _mask |= ProcessColumns.Bit(column);
        }
    }

    /// <summary>The Overview's columns (and the settings default).</summary>
    public static ProcessColumnLayout Default { get; } = new(ProcessColumns.Defaults);

    /// <summary>Visible columns, name first.</summary>
    public IReadOnlyList<ProcessColumn> Columns { get; }

    /// <summary>Visible columns as a bit mask (<see cref="ProcessColumns.Bit"/>).</summary>
    public ulong Mask => _mask;

    /// <summary>Settings keys of <see cref="Columns"/>, in order.</summary>
    public IReadOnlyList<string> Keys => Columns.Select(ProcessColumns.Key).ToList();

    /// <summary>Builds a layout from settings keys; unknown keys are skipped.</summary>
    public static ProcessColumnLayout FromKeys(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var columns = new List<ProcessColumn>();
        foreach (var key in keys)
        {
            if (ProcessColumns.TryParse(key, out var column))
            {
                columns.Add(column);
            }
        }

        return new ProcessColumnLayout(columns);
    }

    public bool Contains(ProcessColumn column) => (_mask & ProcessColumns.Bit(column)) != 0;

    /// <summary>
    /// A copy with <paramref name="column"/> shown or hidden. A shown column goes where the chooser lists it (before
    /// the first visible column that comes after it there), so related columns stay together. The name column cannot
    /// be hidden.
    /// </summary>
    public ProcessColumnLayout With(ProcessColumn column, bool visible)
    {
        if (column == ProcessColumn.Name || visible == Contains(column))
        {
            return this;
        }

        if (!visible)
        {
            return new ProcessColumnLayout(Columns.Where(c => c != column));
        }

        var order = ProcessColumns.All;
        var rank = IndexOf(order, column);
        var columns = Columns.ToList();
        var position = columns.FindIndex(c => c != ProcessColumn.Name && IndexOf(order, c) > rank);
        columns.Insert(position < 0 ? columns.Count : position, column);
        return new ProcessColumnLayout(columns);
    }

    private static int IndexOf(IReadOnlyList<ProcessColumn> order, ProcessColumn column)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == column)
            {
                return i;
            }
        }

        return order.Count;
    }
}

/// <summary>A column header: title with the sort arrow, and whether it is the sorted column.</summary>
public sealed partial class ProcessColumnHeader : ObservableObject
{
    internal ProcessColumnHeader(ProcessColumn column)
    {
        Column = column;
        Text = ProcessColumns.Title(column);
    }

    public ProcessColumn Column { get; }

    [ObservableProperty]
    public partial string Text { get; private set; }

    [ObservableProperty]
    public partial bool IsSorted { get; private set; }

    internal void Refresh(ProcessColumn sortColumn, bool descending)
    {
        IsSorted = Column == sortColumn;
        var title = ProcessColumns.Title(Column);
        Text = IsSorted ? title + (descending ? " ↓" : " ↑") : title;
    }
}

/// <summary>One header per column (indexed by column), plus named ones for compiled bindings.</summary>
public sealed class ProcessColumnHeaders
{
    private readonly ProcessColumnHeader[] _byColumn;

    internal ProcessColumnHeaders()
    {
        _byColumn = new ProcessColumnHeader[ProcessColumns.Count];
        for (var i = 0; i < _byColumn.Length; i++)
        {
            _byColumn[i] = new ProcessColumnHeader((ProcessColumn)i);
        }
    }

    /// <summary>Every header, indexed by <see cref="ProcessColumn"/>.</summary>
    public IReadOnlyList<ProcessColumnHeader> All => _byColumn;

    public ProcessColumnHeader this[ProcessColumn column] => _byColumn[(int)column];

    public ProcessColumnHeader Name => this[ProcessColumn.Name];
    public ProcessColumnHeader Pid => this[ProcessColumn.Pid];
    public ProcessColumnHeader Cpu => this[ProcessColumn.Cpu];
    public ProcessColumnHeader Memory => this[ProcessColumn.Memory];

    internal void Refresh(ProcessColumn sortColumn, bool descending)
    {
        foreach (var header in _byColumn)
        {
            header.Refresh(sortColumn, descending);
        }
    }
}

/// <summary>What all rows of one rebuild share: formatter, available fields, layout, bar scales, package power.</summary>
internal sealed class ProcessRowContext(ProcessTableViewModel table, ValueFormatter formatter, ProcessFields fields,
    ProcessColumnLayout layout, bool showExpanders, bool sumSubtrees, bool showMilestoneRail, ProcessColumn sortColumn,
    double[] maxima, double packagePowerWatts, ulong active, DateTimeOffset now)
{
    public ProcessTableViewModel Table { get; } = table;
    public ValueFormatter Formatter { get; } = formatter;
    public ProcessFields Fields { get; } = fields;
    public ProcessColumnLayout Layout { get; } = layout;
    public bool ShowExpanders { get; } = showExpanders;
    public bool SumSubtrees { get; } = sumSubtrees;
    public bool ShowMilestoneRail { get; } = showMilestoneRail;
    public ProcessColumn SortColumn { get; } = sortColumn;

    /// <summary>Largest value per bar column over the top-level rows (bars are relative to the busiest row).</summary>
    public double[] Maxima { get; } = maxima;

    /// <summary>CPU package power for the power estimate, NaN when the machine has no such sensor.</summary>
    public double PackagePowerWatts { get; } = packagePowerWatts;

    /// <summary>Columns computed in this rebuild; the others read as unavailable.</summary>
    public ulong Active { get; } = active;

    /// <summary>The snapshot's time: the reference "today" of start times.</summary>
    public DateTimeOffset Now { get; } = now;

    /// <summary>Whether start times read differently with <paramref name="other"/>: the local day changed.</summary>
    public bool SameDay(ProcessRowContext other) => Now.LocalDateTime.Date == other.Now.LocalDateTime.Date;

    public bool Has(ProcessFields field) => (Fields & field) == field;

    /// <summary>Whether texts read differently with <paramref name="other"/> (another unit setting or other fields).</summary>
    public bool FormatsLike(ProcessRowContext other) =>
        ReferenceEquals(Formatter, other.Formatter) && Fields == other.Fields;
}

/// <summary>A row of one rebuild before it is loaded into a row object.</summary>
internal readonly record struct ProcessRowSpec(ProcessAggregate Entry, int Depth, bool IsGroup, bool IsExpandable,
    bool IsExpanded, ProcessStatus Status, ProcessMilestone Milestone = default);

/// <summary>What a row is, independent of its values: an application group or one process (pid + start time).</summary>
internal readonly record struct ProcessRowIdentity(bool IsGroup, string? GroupKey, int ProcessId, long StartTimeTicks)
{
    public static ProcessRowIdentity Of(ProcessInfo main, bool isGroup) => isGroup
        ? new(true, main.GroupKey, 0, 0)
        : new(false, null, main.ProcessId, main.StartTimeTicks);

    /// <summary>Same row, or (for a selection that was a group and is now its process, or back) the same process.</summary>
    public bool SameProcess(ProcessInfo main) => ProcessId == main.ProcessId && StartTimeTicks == main.StartTimeTicks;
}

/// <summary>
/// One row of the process table: one process, or one application group ("Firefox ×12"). The table keeps one row
/// object per list position and loads each update's values into it (<see cref="Load"/>): the list's containers and
/// their controls stay in place. Values of every column are kept as numbers (or strings for text columns); a load
/// records which columns changed (<see cref="ChangedColumns"/>) and raises one notification for them, so the row view
/// formats and redraws only those cells. Texts are formatted on demand (<see cref="CellText"/>), so only visible rows
/// and columns pay for formatting.
/// </summary>
public sealed class ProcessRowViewModel : INotifyPropertyChanged
{
    private const double IndentPerLevel = 14;
    private const int MaxIndentLevels = 12;

    private static readonly PropertyChangedEventArgs CellsArgs = new(nameof(ChangedColumns));
    private static readonly PropertyChangedEventArgs ProcessArgs = new(nameof(Process));
    private static readonly PropertyChangedEventArgs KeyArgs = new(nameof(Key));
    private static readonly PropertyChangedEventArgs NameArgs = new(nameof(Name));
    private static readonly PropertyChangedEventArgs CountArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs CountTextArgs = new(nameof(CountText));
    private static readonly PropertyChangedEventArgs DepthArgs = new(nameof(Depth));
    private static readonly PropertyChangedEventArgs IndentArgs = new(nameof(Indent));
    private static readonly PropertyChangedEventArgs IsGroupArgs = new(nameof(IsGroup));
    private static readonly PropertyChangedEventArgs IsExpandableArgs = new(nameof(IsExpandable));
    private static readonly PropertyChangedEventArgs IsExpandedArgs = new(nameof(IsExpanded));
    private static readonly PropertyChangedEventArgs ShowExpanderArgs = new(nameof(ShowExpanderSlot));
    private static readonly PropertyChangedEventArgs LayoutArgs = new(nameof(Layout));
    private static readonly PropertyChangedEventArgs ShowMilestoneRailArgs = new(nameof(ShowMilestoneRail));
    private static readonly PropertyChangedEventArgs MilestoneArgs = new(nameof(Milestone));
    private static readonly PropertyChangedEventArgs IsSubtreeSumArgs = new(nameof(IsSubtreeSum));

    private static readonly PropertyChangedEventArgs[] StatusArgs =
        [new(nameof(Status)), new(nameof(IsNew)), new(nameof(IsHot)), new(nameof(HasStatus))];

    private readonly double[] _values = new double[ProcessColumns.Count];
    private readonly string?[] _texts = new string?[ProcessColumns.Count];
    private ProcessRowContext _context;
    private string? _key;
    private MemoryTrendReading _trend = MemoryTrendReading.Unknown;

    internal ProcessRowViewModel(ProcessRowContext context, in ProcessRowSpec spec)
    {
        _context = context;
        Process = spec.Entry.Main;
        Array.Fill(_values, double.NaN);
        Load(context, spec);
        ChangedColumns = ProcessColumns.AllColumns;
    }

    /// <summary>Stable across updates ("g:" + group key, or "p:" + pid + start time); keeps the selection.</summary>
    public string Key => _key ??= IsGroup
        ? "g:" + Process.GroupKey
        : string.Create(CultureInfo.InvariantCulture, $"p:{Process.ProcessId}:{Process.StartTimeTicks}");

    /// <summary>
    /// The process (for a group: its main process, the one that started first). Announced only when the row shows
    /// another process; the record of the same process is replaced silently with every sample.
    /// </summary>
    public ProcessInfo Process { get; private set; }

    public string Name => Process.Name.Length > 0 ? Process.Name : SensorFormatter.NotAvailable;

    public int Count { get; private set; }

    public int ProcessId => Process.ProcessId;

    /// <summary>Nesting level (tree mode, or a group's member).</summary>
    public int Depth { get; private set; }

    public bool IsGroup { get; private set; }

    public bool IsExpandable { get; private set; }

    public bool IsExpanded { get; private set; }

    public ProcessStatus Status { get; private set; }

    public bool IsNew => Status == ProcessStatus.New;

    public bool IsHot => Status == ProcessStatus.HighCpu;

    public bool HasStatus => Status != ProcessStatus.None;

    /// <summary>Whether the table shows an expander column (tree mode, or groups that expand).</summary>
    public bool ShowExpanderSlot => _context.ShowExpanders;

    /// <summary>Whether this tree row's additive columns are rolled up across itself and its descendants.</summary>
    public bool IsSubtreeSum => _context.SumSubtrees && !IsGroup && Count > 1;

    /// <summary>Whether the table shows the left-side value-threshold milestone rail.</summary>
    public bool ShowMilestoneRail => _context.ShowMilestoneRail;

    /// <summary>Value-threshold milestone at the top edge of this row, or <see cref="ProcessMilestone.None"/>.</summary>
    public ProcessMilestone Milestone { get; private set; }

    /// <summary>Metric colour of the sorted column for the milestone tick, or <see cref="ProcessCellBar.None"/>.</summary>
    public ProcessCellBar MilestoneBar => ProcessColumns.Spec(_context.SortColumn).Bar;

    /// <summary>Tooltip describing the milestone band on this row, or null when the row has no milestone.</summary>
    public string? MilestoneToolTip() =>
        ProcessMilestones.FormatToolTip(_context.SortColumn, _context.Formatter.NetworkUnit, Milestone);

    public Thickness Indent => new(Math.Min(Depth, MaxIndentLevels) * IndentPerLevel, 0, 0, 0);

    public ProcessColumnLayout Layout => _context.Layout;

    /// <summary>Expands or collapses this row (the table's command, with the row as parameter).</summary>
    public IRelayCommand<ProcessRowViewModel?> ToggleExpandCommand => _context.Table.ToggleExpandCommand;

    public string CountText => Count > 1 ? "×" + Count.ToString(CultureInfo.InvariantCulture) : "";

    /// <summary>Columns (<see cref="ProcessColumns.Bit"/>) whose value or text changed with the last load.</summary>
    public ulong ChangedColumns { get; private set; }

    /// <summary>Summed CPU share of the machine in percent; NaN when unknown (first sample) or not reported.</summary>
    public double CpuPercent => Value(ProcessColumn.Cpu);

    /// <summary>Private memory (summed for a group); 0 when not reported.</summary>
    public ulong MemoryBytes => Bytes(ProcessColumn.Memory);

    public ulong WorkingSetBytes => Bytes(ProcessColumn.WorkingSet);

    public string PidText => CellText(ProcessColumn.Pid);

    public string CpuText => CellText(ProcessColumn.Cpu);

    public string MemoryText => CellText(ProcessColumn.Memory);

    public string WorkingSetText => CellText(ProcessColumn.WorkingSet);

    public string ThreadsText => CellText(ProcessColumn.Threads);

    public string HandlesText => CellText(ProcessColumn.Handles);

    public string IoReadText => CellText(ProcessColumn.IoRead);

    public string IoWriteText => CellText(ProcessColumn.IoWrite);

    public string UserText => CellText(ProcessColumn.User);

    public string PathText => CellText(ProcessColumn.Path);

    /// <summary>CPU relative to the busiest row, for the inline bar.</summary>
    public double CpuFraction => BarFraction(ProcessColumn.Cpu);

    /// <summary>Private memory relative to the largest row, for the inline bar.</summary>
    public double MemoryFraction => BarFraction(ProcessColumn.Memory);

    /// <summary>
    /// Direction of private memory over the last samples (for a group: of its processes' total); unknown while the
    /// trend column is neither shown nor sorted by.
    /// </summary>
    public ProcessTrend MemoryTrend => _trend.Trend;

    /// <summary>The memory trend with its rate and the samples it rests on.</summary>
    public MemoryTrendReading MemoryTrendReading => _trend;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool HasChanged(ProcessColumn column) => (ChangedColumns & ProcessColumns.Bit(column)) != 0;

    /// <summary>
    /// The numeric value of a column (NaN when unavailable); NaN for text columns and for columns the table does
    /// not compute now (neither shown nor sorted by).
    /// </summary>
    public double Value(ProcessColumn column) => _values[(int)column];

    /// <summary>The text of a text column (null when unknown, or when a group's processes differ).</summary>
    public string? TextValue(ProcessColumn column) => _texts[(int)column];

    /// <summary>The cell's text in the column's unit, or a dash.</summary>
    public string CellText(ProcessColumn column)
    {
        var i = (int)column;
        if (column == ProcessColumn.Name)
        {
            return Name;
        }

        if (column == ProcessColumn.MemoryTrend)
        {
            // Steady: the mark says it; a "+12 KiB/min" of noise would only distract. Too new: "new", no arrow.
            switch (MemoryTrend)
            {
                case ProcessTrend.Flat:
                    return "";
                case ProcessTrend.New:
                    return "new";
            }
        }

        return ProcessColumns.Format(column, _values[i], _texts[i], _context.Formatter, _context.Now);
    }

    /// <summary>A value relative to the largest row's, 0–1, for the inline bar; 0 for columns without a bar.</summary>
    public double BarFraction(ProcessColumn column)
    {
        var i = (int)column;
        var max = _context.Maxima[i];
        var value = _values[i];
        return max > 0 && double.IsFinite(value) && value > 0 ? Math.Min(1, value / max) : 0;
    }

    /// <summary>Colour meaning of a cell: warnings for suspended processes, the direction of the memory trend.</summary>
    public ProcessCellEmphasis Emphasis(ProcessColumn column)
    {
        if (column == ProcessColumn.MemoryTrend)
        {
            return MemoryTrend switch
            {
                ProcessTrend.Up => ProcessCellEmphasis.Up,
                ProcessTrend.Down => ProcessCellEmphasis.Down,
                ProcessTrend.Flat => ProcessCellEmphasis.Flat,
                _ => ProcessCellEmphasis.Normal,
            };
        }

        if (column == ProcessColumn.Status && _values[(int)column] is var status && !double.IsNaN(status) &&
            (Core.Processes.ProcessStatus)(int)status != Core.Processes.ProcessStatus.Running)
        {
            return ProcessCellEmphasis.Warn;
        }

        return ProcessCellEmphasis.Normal;
    }

    /// <summary>
    /// The tooltip of a cell: the exact memory change, how power is estimated, why network is missing, the full text
    /// of long values, why a group shows a dash. Null when the cell says it all.
    /// </summary>
    public string? CellToolTip(ProcessColumn column)
    {
        var spec = ProcessColumns.Spec(column);
        var i = (int)column;
        switch (column)
        {
            case ProcessColumn.Network when !_context.Has(ProcessFields.Network):
                return _context.Table.NetworkUnavailableText;
            case ProcessColumn.MemoryTrend when _context.Has(ProcessFields.PrivateBytes):
                return ProcessColumns.TrendToolTip(_trend, _context.Formatter);
            case ProcessColumn.Power when _context.Has(ProcessFields.CpuTime):
            {
                var powerTip = ProcessColumns.PowerToolTip(_values[(int)ProcessColumn.Cpu], _context.PackagePowerWatts,
                    _context.Formatter);
                return IsSubtreeSum && double.IsFinite(_values[i])
                    ? SubtreeToolTip(column, i) + "\n" + powerTip
                    : powerTip;
            }
        }

        if (IsSubtreeSum && spec.Aggregate == ProcessColumnAggregate.Sum && double.IsFinite(_values[i]))
        {
            return SubtreeToolTip(column, i);
        }

        if (IsGroup && Count > 1 && (spec.IsText ? _texts[i] is null : double.IsNaN(_values[i])) &&
            (spec.Aggregate == ProcessColumnAggregate.None ||
             (spec.Aggregate == ProcessColumnAggregate.Shared && _context.Has(spec.Field))))
        {
            return spec.Aggregate == ProcessColumnAggregate.None
                ? "Not summed for an application: expand it to see each process."
                : "Differs between the processes of this application (or is not readable).";
        }

        return spec.IsText && column != ProcessColumn.Name ? _texts[i] : null;
    }

    private string SubtreeToolTip(ProcessColumn column, int index)
    {
        var self = ProcessColumns.Value(column, Process, _context.Table.Snapshot, _context.PackagePowerWatts);
        var selfText = ProcessColumns.Format(column, self, null, _context.Formatter, _context.Now);
        var totalText = ProcessColumns.Format(column, _values[index], null, _context.Formatter, _context.Now);
        return string.Create(CultureInfo.InvariantCulture,
            $"Subtree total ({Count} processes): {totalText} · Self: {selfText}");
    }

    /// <summary>
    /// Loads a freshly built row (same table) and raises change notifications for what changed. Every value is
    /// copied, so afterwards this row reads exactly like the spec.
    /// </summary>
    internal void Load(ProcessRowContext context, in ProcessRowSpec spec)
    {
        // Everything is assigned first and announced afterwards, so a handler never reads a half-loaded row.
        var entry = spec.Entry;
        var oldContext = _context;
        var oldProcess = Process;
        var old = (Count, Depth, IsGroup, IsExpandable, IsExpanded, Status);
        var oldIsSubtreeSum = IsSubtreeSum;
        var oldMilestone = Milestone;
        var identityChanged = IsGroup != spec.IsGroup || (spec.IsGroup
            ? !string.Equals(oldProcess.GroupKey, entry.Main.GroupKey, StringComparison.Ordinal)
            : oldProcess.ProcessId != entry.Main.ProcessId || oldProcess.StartTimeTicks != entry.Main.StartTimeTicks);

        _context = context;
        Process = entry.Main;
        Count = entry.Count;
        Depth = spec.Depth;
        IsGroup = spec.IsGroup;
        IsExpandable = spec.IsExpandable;
        IsExpanded = spec.IsExpanded;
        Status = spec.Status;
        Milestone = spec.Milestone;
        if (identityChanged)
        {
            _key = null;
        }

        var changed = 0UL;
        var values = entry.Values;
        var texts = entry.Texts;
        var active = context.Active;
        for (var i = 0; i < _values.Length; i++)
        {
            // Columns not computed this time (hidden, not sorted by) read as unavailable; when one is shown, the
            // next rebuild computes it, and the change from NaN marks it for drawing.
            var shown = (active & (1UL << i)) != 0;
            var value = shown ? values[i] : double.NaN;
            var text = shown ? texts[i] : null;

            // Equals, not ==: NaN (unknown CPU on the first sample) equals NaN here, so it is not "changed" every update.
            if (!_values[i].Equals(value))
            {
                _values[i] = value;
                changed |= 1UL << i;
            }

            if (!string.Equals(_texts[i], text, StringComparison.Ordinal))
            {
                _texts[i] = text;
                changed |= 1UL << i;
            }
        }

        if (entry.Trend != _trend)
        {
            // Samples and span change the tooltip even when the arrow and the rate stay.
            _trend = entry.Trend;
            changed |= ProcessColumns.Bit(ProcessColumn.MemoryTrend);
        }

        if (!oldContext.FormatsLike(context) || oldContext.SumSubtrees != context.SumSubtrees)
        {
            changed = ProcessColumns.AllColumns;
        }
        else if (!ReferenceEquals(oldContext.Maxima, context.Maxima))
        {
            for (var i = 0; i < _values.Length; i++)
            {
                if (!oldContext.Maxima[i].Equals(context.Maxima[i]))
                {
                    changed |= 1UL << i;
                }
            }
        }

        if (context.Has(ProcessFields.Network) != oldContext.Has(ProcessFields.Network) ||
            !context.PackagePowerWatts.Equals(oldContext.PackagePowerWatts))
        {
            // Tooltips of these columns follow the context.
            changed |= ProcessColumns.Bit(ProcessColumn.Network) | ProcessColumns.Bit(ProcessColumn.Power);
        }

        if (!context.SameDay(oldContext))
        {
            // A start "today" shows no date; after midnight the same start needs one.
            changed |= ProcessColumns.Bit(ProcessColumn.StartTime);
        }

        ChangedColumns = changed;
        if (PropertyChanged is null)
        {
            return;
        }

        if (oldContext.ShowExpanders != context.ShowExpanders)
        {
            Raise(ShowExpanderArgs);
        }

        if (oldContext.ShowMilestoneRail != context.ShowMilestoneRail)
        {
            Raise(ShowMilestoneRailArgs);
        }

        if (oldMilestone != Milestone || oldContext.SortColumn != context.SortColumn)
        {
            Raise(MilestoneArgs);
        }

        if (oldIsSubtreeSum != IsSubtreeSum)
        {
            Raise(IsSubtreeSumArgs);
        }

        if (!ReferenceEquals(oldContext.Layout, context.Layout))
        {
            Raise(LayoutArgs);
        }

        if (identityChanged)
        {
            Raise(KeyArgs);
            Raise(ProcessArgs);
        }

        if (!string.Equals(oldProcess.Name, Process.Name, StringComparison.Ordinal))
        {
            Raise(NameArgs);
        }

        if (old.Count != Count)
        {
            Raise(CountArgs);
            Raise(CountTextArgs);
        }

        if (old.Depth != Depth)
        {
            Raise(DepthArgs);
            Raise(IndentArgs);
        }

        if (old.IsGroup != IsGroup)
        {
            Raise(IsGroupArgs);
        }

        if (old.IsExpandable != IsExpandable)
        {
            Raise(IsExpandableArgs);
        }

        if (old.IsExpanded != IsExpanded)
        {
            Raise(IsExpandedArgs);
        }

        if (old.Status != Status)
        {
            foreach (var args in StatusArgs)
            {
                Raise(args);
            }
        }

        if (changed != 0)
        {
            Raise(CellsArgs);
        }
    }

    internal ProcessRowIdentity Identity => ProcessRowIdentity.Of(Process, IsGroup);

    private ulong Bytes(ProcessColumn column) => _values[(int)column] is var value && double.IsFinite(value) && value > 0
        ? (ulong)value
        : 0;

    private void Raise(PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, args);
}

/// <summary>
/// What one rebuild reads: the snapshot (fields, time, parents) and the columns that are shown, sorted by or needed.
/// </summary>
internal readonly record struct ProcessReadContext(ProcessSnapshot Snapshot, ProcessFields Fields, ulong Supported,
    ulong Active, double PackagePowerWatts);

/// <summary>
/// Values of one row: a single process or all processes of a group, per column (<see cref="ProcessColumnAggregate"/>:
/// sums of the members that report a value, a shared value or a dash, the main process's identity). Only the active
/// columns (shown, sorted by, or needed by them) are computed. Pooled by the table and reused across updates, so a
/// rebuild allocates no per-row value arrays.
/// </summary>
internal sealed class ProcessAggregate
{
    private ulong _available;
    private ulong _mismatch;

    public double[] Values { get; } = new double[ProcessColumns.Count];
    public string?[] Texts { get; } = new string?[ProcessColumns.Count];
    public ProcessInfo Main { get; private set; } = null!;
    public List<ProcessInfo> Members { get; } = [];
    public bool KeepsMembers { get; private set; }
    public int Count { get; private set; }

    /// <summary>The memory trend of the row (a process, or a group's total), from the table's tracker.</summary>
    public MemoryTrendReading Trend { get; private set; } = MemoryTrendReading.Unknown;

    public void Reset(ProcessInfo first, bool keepMembers)
    {
        Main = first;
        Trend = MemoryTrendReading.Unknown;
        KeepsMembers = keepMembers;
        Members.Clear();
        Count = 0;
        _available = 0;
        _mismatch = 0;
    }

    public void Add(ProcessInfo process, in ProcessReadContext read)
    {
        Count++;
        if (KeepsMembers)
        {
            Members.Add(process);
        }

        // Main columns are read from the final main process; an unreadable value is left out of sums.
        for (var bits = ProcessColumns.AvailableColumns(process, read.Supported) & read.Active & ~MainColumns;
             bits != 0; bits &= bits - 1)
        {
            var i = BitOperations.TrailingZeroCount(bits);
            var column = (ProcessColumn)i;
            var bit = 1UL << i;
            var first = (_available & bit) == 0;
            _available |= bit;
            if ((ProcessColumns.TextColumns & bit) != 0)
            {
                var text = ProcessColumns.ReadText(column, process, read.Snapshot);
                if (first)
                {
                    Texts[i] = text;
                }
                else if (!string.Equals(Texts[i], text, StringComparison.Ordinal))
                {
                    _mismatch |= bit;
                }

                continue;
            }

            var value = ProcessColumns.ReadValue(column, process, read.Snapshot, read.PackagePowerWatts);
            if (first)
            {
                Values[i] = value;
            }
            else if ((SumColumns & bit) != 0)
            {
                // NaN propagates on purpose: a group with a member whose rate is not known yet has an unknown total.
                Values[i] += value;
            }
            else if (!Values[i].Equals(value))
            {
                _mismatch |= bit;
            }
        }

        if (process.StartTimeTicks < Main.StartTimeTicks ||
            (process.StartTimeTicks == Main.StartTimeTicks && process.ProcessId < Main.ProcessId))
        {
            Main = process;
        }
    }

    /// <summary>
    /// Finishes the values after the last <see cref="Add"/>: the main process's identity, dashes where no member
    /// reported a value, and dashes for columns a group cannot show (not additive, or different per member).
    /// </summary>
    public void Complete(in ProcessReadContext read)
    {
        var mainAvailable = ProcessColumns.AvailableColumns(Main, read.Supported);
        for (var bits = read.Active; bits != 0; bits &= bits - 1)
        {
            var i = BitOperations.TrailingZeroCount(bits);
            var bit = 1UL << i;
            var text = (ProcessColumns.TextColumns & bit) != 0;
            if ((MainColumns & bit) != 0)
            {
                var has = (mainAvailable & bit) != 0;
                Values[i] = has && !text
                    ? ProcessColumns.ReadValue((ProcessColumn)i, Main, read.Snapshot, read.PackagePowerWatts)
                    : double.NaN;
                Texts[i] = has && text ? ProcessColumns.ReadText((ProcessColumn)i, Main, read.Snapshot) : null;
                continue;
            }

            var blank = (_available & bit) == 0 ||
                (Count > 1 && ((NoneColumns & bit) != 0 || (_mismatch & bit) != 0));
            if (blank || text)
            {
                Values[i] = double.NaN;
            }

            if (blank || !text)
            {
                Texts[i] = null;
            }
        }
    }

    /// <summary>
    /// Sets the memory trend. The trend column's value (what it sorts by) is the rate in bytes per second of a growing
    /// or shrinking row, 0 for a steady one (its slope is noise: no detectable change), and NaN while the trend is
    /// unknown or too new, so sorting puts growing first, then steady, then shrinking, and unknown last.
    /// </summary>
    public void SetTrend(in MemoryTrendReading trend)
    {
        Trend = trend;
        Values[(int)ProcessColumn.MemoryTrend] = trend.Trend switch
        {
            ProcessTrend.Up or ProcessTrend.Down => trend.BytesPerSecond,
            ProcessTrend.Flat => 0,
            _ => double.NaN,
        };
    }

    /// <summary>
    /// Adds a child subtree's process count and additive (<see cref="ProcessColumnAggregate.Sum"/>) values into this
    /// tree node. Identity and non-additive columns stay this process's own. Finite values accumulate even if another
    /// descendant is NaN (e.g., a freshly spawned process on its first sample); if no process in the subtree has a
    /// finite value, the column stays NaN.
    /// </summary>
    public void RollUpSubtree(ProcessAggregate child, in ProcessReadContext read)
    {
        Count += child.Count;
        for (var bits = read.Active & SumColumns; bits != 0; bits &= bits - 1)
        {
            var i = BitOperations.TrailingZeroCount(bits);
            var childValue = child.Values[i];
            if (!double.IsFinite(childValue))
            {
                continue;
            }

            Values[i] = double.IsFinite(Values[i]) ? Values[i] + childValue : childValue;
        }
    }

    private static readonly ulong MainColumns = Columns(ProcessColumnAggregate.Main);
    private static readonly ulong SumColumns = Columns(ProcessColumnAggregate.Sum);
    private static readonly ulong NoneColumns = Columns(ProcessColumnAggregate.None);

    private static ulong Columns(ProcessColumnAggregate aggregate)
    {
        var mask = 0UL;
        foreach (var column in ProcessColumns.All)
        {
            if (ProcessColumns.Spec(column).Aggregate == aggregate)
            {
                mask |= ProcessColumns.Bit(column);
            }
        }

        return mask;
    }
}

/// <summary>
/// Sortable, filterable process list: flat, grouped by application (<see cref="ProcessInfo.GroupKey"/>, groups
/// expand to their processes) or as a tree by parent pid. Filtering matches name, path and user (case-insensitive)
/// or a pid prefix of any process before grouping, so typing a pid finds its application; in tree mode the
/// ancestors of a match stay visible for context. Columns a platform does not fill
/// (<see cref="ProcessSnapshot.Fields"/>) or could not read for a process show a dash. A rebuild reuses its row
/// objects, value arrays and lookup tables, so an update allocates little beyond what changed. UI thread only.
/// </summary>
public sealed partial class ProcessTableViewModel : ObservableObject
{
    /// <summary>Started this recently: the row shows the "new" dot.</summary>
    internal static readonly TimeSpan NewProcessAge = TimeSpan.FromSeconds(30);

    /// <summary>Share of the whole machine above which a row shows the "high CPU" dot.</summary>
    internal const double HighCpuPercent = 10;

    private static readonly ProcessColumn[] BarColumns =
        [.. ProcessColumns.All.Where(static c => ProcessColumns.Spec(c).Bar != ProcessCellBar.None)];

    private readonly HashSet<string> _expandedGroups = new(StringComparer.Ordinal);
    private readonly HashSet<(int ProcessId, long StartTimeTicks)> _collapsedNodes = [];
    private readonly ObservableCollection<ProcessRowViewModel> _rows = [];
    private readonly List<ProcessAggregate> _pool = [];
    private readonly List<ProcessAggregate> _entries = [];
    private readonly List<ProcessAggregate> _members = [];
    private readonly List<ProcessRowSpec> _specs = [];
    private readonly Dictionary<string, ProcessAggregate> _groups = new(StringComparer.Ordinal);
    private readonly MemoryTrendTracker _trends = new();
    private readonly Comparison<ProcessAggregate> _compare;
    private int _poolUsed;
    private ProcessReadContext _read;
    private ProcessSnapshot _snapshot = ProcessSnapshot.Empty;
    private bool _rebuilding;
    private ProcessRowIdentity? _selected;

    public ProcessTableViewModel()
    {
        _compare = Compare;
        Headers.Refresh(SortColumn, SortDescending);
    }

    /// <summary>Raised when the selected row changed to another row (not when the same row was rebuilt).</summary>
    public event Action? SelectionChanged;

    /// <summary>Raised when a process was programmatically selected and should be scrolled into view.</summary>
    public event Action<ProcessRowViewModel>? ScrollRequested;

    /// <summary>
    /// The rows in display order. One collection for the table's lifetime whose row objects are reloaded in place on
    /// every update (rows are added or removed only at the end), so the list keeps its containers.
    /// </summary>
    public IReadOnlyList<ProcessRowViewModel> Rows => _rows;

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    [ObservableProperty]
    public partial ProcessColumn SortColumn { get; private set; } = ProcessColumn.Cpu;

    [ObservableProperty]
    public partial bool SortDescending { get; private set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupByApplication), nameof(IsFlat), nameof(IsGrouped), nameof(IsTree),
        nameof(ShowExpanders), nameof(CanShowMilestones), nameof(ShowMilestoneRail))]
    public partial ProcessListMode Mode { get; set; } = ProcessListMode.Grouped;

    /// <summary>
    /// In tree mode, roll up additive columns (CPU, memory, I/O, threads, handles, …) across each node and all its
    /// descendants, and sort siblings by that subtree total. Off by default so each tree node shows its own values.
    /// </summary>
    [ObservableProperty]
    public partial bool SumSubtrees { get; set; }

    /// <summary>
    /// Show the left-side value-threshold milestone ruler when sorting by a numeric column in flat or grouped mode.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMilestoneRail))]
    public partial bool ShowMilestones { get; set; }

    /// <summary>Whether groups can be expanded to their processes (the Processes page); the Overview keeps one row per group.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowExpanders))]
    public partial bool AllowExpand { get; set; }

    [ObservableProperty]
    public partial ProcessColumnLayout Layout { get; set; } = ProcessColumnLayout.Default;

    [ObservableProperty]
    public partial ValueFormatter Formatter { get; set; } = ValueFormatter.Default;

    [ObservableProperty]
    public partial ProcessRowViewModel? SelectedRow { get; set; }

    /// <summary>All processes in the snapshot (not only the filtered ones), as the panel header shows.</summary>
    [ObservableProperty]
    public partial string ProcessCountText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>No process list was read yet: the table says "Collecting …" instead of looking empty.</summary>
    [ObservableProperty]
    public partial bool IsCollecting { get; private set; } = true;

    /// <summary>
    /// CPU package power in watts for the power estimate (NaN when the machine has none). Set before
    /// <see cref="Update"/>; read at the next rebuild.
    /// </summary>
    public double PackagePowerWatts { get; set; } = double.NaN;

    public ProcessColumnHeaders Headers { get; } = new();

    /// <summary>
    /// Keep memory trends even while the trend column is hidden (the Processes page: its details drawer shows the
    /// trend). Otherwise trends are tracked only while the column is shown or sorted by, and forgotten when it is not.
    /// </summary>
    public bool TrackMemoryTrend { get; set; }

    /// <summary>Why the network column is a dash (platform-aware, <see cref="ProcessColumns.TrafficUnavailableText"/>).</summary>
    public string NetworkUnavailableText { get; set; } = ProcessColumns.TrafficUnavailableText(
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : null);

    /// <summary>The memory trend of one process (the details drawer).</summary>
    public MemoryTrendReading MemoryTrendOf(ProcessInfo process) => _trends.Process(process);

    /// <summary>The latest snapshot.</summary>
    public ProcessSnapshot Snapshot => _snapshot;

    /// <summary>Grouped (true) or flat (false); tree mode reads as not grouped.</summary>
    public bool GroupByApplication
    {
        get => Mode == ProcessListMode.Grouped;
        set => Mode = value ? ProcessListMode.Grouped : ProcessListMode.Flat;
    }

    public bool IsFlat => Mode == ProcessListMode.Flat;
    public bool IsGrouped => Mode == ProcessListMode.Grouped;
    public bool IsTree => Mode == ProcessListMode.Tree;

    /// <summary>Rows reserve an expander column (tree mode, or groups that expand); the name header lines up with it.</summary>
    public bool ShowExpanders => Mode == ProcessListMode.Tree || (Mode == ProcessListMode.Grouped && AllowExpand);

    /// <summary>The current view mode and sort column support value-threshold milestones.</summary>
    public bool CanShowMilestones => Mode != ProcessListMode.Tree && ProcessMilestones.Supports(SortColumn);

    /// <summary>The left-side value-threshold milestone ruler is currently shown.</summary>
    public bool ShowMilestoneRail => ShowMilestones && CanShowMilestones;

    public string NameHeader => Headers.Name.Text;
    public string PidHeader => Headers.Pid.Text;
    public string CpuHeader => Headers.Cpu.Text;
    public string MemoryHeader => Headers.Memory.Text;

    public bool IsNameSorted => SortColumn == ProcessColumn.Name;
    public bool IsPidSorted => SortColumn == ProcessColumn.Pid;
    public bool IsCpuSorted => SortColumn == ProcessColumn.Cpu;
    public bool IsMemorySorted => SortColumn == ProcessColumn.Memory;

    public void Update(ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        IsCollecting = snapshot.Time == DateTimeOffset.MinValue;
        ProcessCountText = IsCollecting
            ? SensorFormatter.NotAvailable
            : ValueFormatter.FormatCount(snapshot.Processes.Count);
        if (TrackMemoryTrend || (ActiveColumns() & ProcessColumns.Bit(ProcessColumn.MemoryTrend)) != 0)
        {
            _trends.Observe(snapshot);
        }
        else
        {
            _trends.Clear();
        }

        Rebuild();
    }

    /// <summary>Sorts by a column; the active column toggles direction. Numbers start descending, text and ids ascending.</summary>
    [RelayCommand]
    public void Sort(ProcessColumn column)
    {
        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            // Ids (PID, session, priority) read like names, so they start ascending, as PID always has.
            var spec = ProcessColumns.Spec(column);
            SortDescending = spec.IsNumeric && spec.Format != ProcessCellFormat.Id;
        }

        Headers.Refresh(SortColumn, SortDescending);
        OnPropertyChanged(nameof(NameHeader));
        OnPropertyChanged(nameof(PidHeader));
        OnPropertyChanged(nameof(CpuHeader));
        OnPropertyChanged(nameof(MemoryHeader));
        OnPropertyChanged(nameof(IsNameSorted));
        OnPropertyChanged(nameof(IsPidSorted));
        OnPropertyChanged(nameof(IsCpuSorted));
        OnPropertyChanged(nameof(IsMemorySorted));
        OnPropertyChanged(nameof(CanShowMilestones));
        OnPropertyChanged(nameof(ShowMilestoneRail));
        Rebuild();
    }

    [RelayCommand]
    private void SetMode(ProcessListMode mode) => Mode = mode;

    /// <summary>Expands a collapsed row or collapses an expanded one.</summary>
    [RelayCommand]
    public void ToggleExpand(ProcessRowViewModel? row)
    {
        if (row is null || !row.IsExpandable)
        {
            return;
        }

        if (Mode == ProcessListMode.Tree)
        {
            var node = (row.Process.ProcessId, row.Process.StartTimeTicks);
            if (!_collapsedNodes.Remove(node))
            {
                _collapsedNodes.Add(node);
            }
        }
        else if (Mode == ProcessListMode.Grouped && !_expandedGroups.Remove(row.Process.GroupKey))
        {
            _expandedGroups.Add(row.Process.GroupKey);
        }

        Rebuild();
    }

    /// <summary>
    /// Selects the row of a process and makes it visible: clears a filter that hides it, expands its group (or its
    /// ancestors in tree mode). Returns false when the process is not in the latest snapshot.
    /// </summary>
    public bool Select(int processId)
    {
        ProcessInfo? target = null;
        foreach (var process in _snapshot.Processes)
        {
            if (process.ProcessId == processId)
            {
                target = process;
                break;
            }
        }

        if (target is null)
        {
            return false;
        }

        if (FilterText.Trim().Length > 0 && !Matches(target, FilterText.Trim()))
        {
            _rebuilding = true;
            try
            {
                FilterText = "";
            }
            finally
            {
                _rebuilding = false;
            }
        }

        if (Mode == ProcessListMode.Grouped && AllowExpand)
        {
            var members = 0;
            foreach (var process in _snapshot.Processes)
            {
                if (process.GroupKey == target.GroupKey)
                {
                    members++;
                }
            }

            if (members > 1)
            {
                _expandedGroups.Add(target.GroupKey);
            }
        }
        else if (Mode == ProcessListMode.Tree)
        {
            var guard = 0;
            for (var parent = _snapshot.ParentOf(target); parent is not null && guard++ < _snapshot.Processes.Count;
                 parent = _snapshot.ParentOf(parent))
            {
                _collapsedNodes.Remove((parent.ProcessId, parent.StartTimeTicks));
            }
        }

        Rebuild();
        var row = Rows.FirstOrDefault(r => !r.IsGroup && r.ProcessId == processId) ??
            Rows.FirstOrDefault(r => r.ProcessId == processId);
        SelectedRow = row;
        if (row is not null)
        {
            ScrollRequested?.Invoke(row);
        }

        return row is not null;
    }

    partial void OnFilterTextChanged(string value) => Rebuild();

    partial void OnModeChanged(ProcessListMode value) => Rebuild();

    partial void OnSumSubtreesChanged(bool value)
    {
        if (Mode == ProcessListMode.Tree)
        {
            Rebuild();
        }
    }

    partial void OnShowMilestonesChanged(bool value) => Rebuild();

    partial void OnAllowExpandChanged(bool value) => Rebuild();

    partial void OnLayoutChanged(ProcessColumnLayout value) => Rebuild();

    partial void OnFormatterChanged(ValueFormatter value) => Rebuild();

    partial void OnSelectedRowChanged(ProcessRowViewModel? value)
    {
        // While rows are replaced the list box clears its selection for a moment; that is not a user's change.
        if (_rebuilding)
        {
            return;
        }

        var identity = value?.Identity;
        if (identity != _selected)
        {
            _selected = identity;
            SelectionChanged?.Invoke();
        }
    }

    private void Rebuild()
    {
        if (_rebuilding)
        {
            return;
        }

        using var measure = PerfCounters.Start(PerfCounter.ProcessTableRebuild);
        var previous = SelectedRow?.Identity;
        var filter = FilterText.Trim();
        _poolUsed = 0;
        _specs.Clear();
        _read = new ProcessReadContext(_snapshot, _snapshot.Fields, ProcessColumns.SupportedColumns(_snapshot.Fields),
            ActiveColumns(), PackagePowerWatts);
        var context = Mode switch
        {
            ProcessListMode.Flat => BuildFlat(filter),
            ProcessListMode.Tree => BuildTree(filter),
            _ => BuildGrouped(filter),
        };

        var selectedIndex = previous is { } identity ? FindIndex(identity) : -1;
        ProcessRowViewModel? selected;
        _rebuilding = true;
        try
        {
            Load(context);
            selected = selectedIndex >= 0 ? _rows[selectedIndex] : null;
            SelectedRow = selected;
        }
        finally
        {
            _rebuilding = false;
        }

        var now = selected?.Identity;
        if (now != _selected)
        {
            _selected = now;
            SelectionChanged?.Invoke();
        }
    }

    /// <summary>The row of an identity: the same row, or else a row of the same process.</summary>
    private int FindIndex(ProcessRowIdentity identity)
    {
        for (var i = 0; i < _specs.Count; i++)
        {
            if (ProcessRowIdentity.Of(_specs[i].Entry.Main, _specs[i].IsGroup) == identity)
            {
                return i;
            }
        }

        if (identity.IsGroup)
        {
            return -1;
        }

        for (var i = 0; i < _specs.Count; i++)
        {
            if (identity.SameProcess(_specs[i].Entry.Main))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Loads the built rows into the existing row objects; only the tail is added or removed.</summary>
    private void Load(ProcessRowContext context)
    {
        var common = Math.Min(_rows.Count, _specs.Count);
        for (var i = 0; i < common; i++)
        {
            _rows[i].Load(context, _specs[i]);
        }

        for (var i = _rows.Count - 1; i >= _specs.Count; i--)
        {
            _rows.RemoveAt(i);
        }

        for (var i = common; i < _specs.Count; i++)
        {
            _rows.Add(new ProcessRowViewModel(context, _specs[i]));
        }
    }

    private ProcessAggregate Rent(ProcessInfo first, bool keepMembers)
    {
        if (_poolUsed == _pool.Count)
        {
            _pool.Add(new ProcessAggregate());
        }

        var aggregate = _pool[_poolUsed++];
        aggregate.Reset(first, keepMembers);
        return aggregate;
    }

    private ProcessAggregate Single(ProcessInfo process)
    {
        var entry = Rent(process, keepMembers: false);
        entry.Add(process, _read);
        entry.Complete(_read);
        if ((_read.Active & ProcessColumns.Bit(ProcessColumn.MemoryTrend)) != 0)
        {
            entry.SetTrend(_trends.Process(process));
        }

        return entry;
    }

    /// <summary>The columns a rebuild computes: shown, sorted by, CPU (status dots) and what shown columns depend on.</summary>
    private ulong ActiveColumns()
    {
        return Layout.Mask | ProcessColumns.Bit(SortColumn) | ProcessColumns.Bit(ProcessColumn.Cpu);
    }

    private ProcessRowContext BuildFlat(string filter)
    {
        _entries.Clear();
        foreach (var process in _snapshot.Processes)
        {
            if (filter.Length == 0 || Matches(process, filter))
            {
                _entries.Add(Single(process));
            }
        }

        var showMilestones = ShowMilestoneRail;
        var context = Context(_entries, showExpanders: false, sumSubtrees: false, showMilestoneRail: showMilestones);
        _entries.Sort(_compare);
        var previousBand = int.MinValue;
        var sortIndex = (int)SortColumn;
        var networkUnit = Formatter.NetworkUnit;
        foreach (var entry in _entries)
        {
            var milestone = ProcessMilestone.None;
            if (showMilestones)
            {
                var band = ProcessMilestones.BandOf(SortColumn, entry.Values[sortIndex], networkUnit);
                milestone = ProcessMilestones.MarkerFor(SortColumn, networkUnit, SortDescending, band, previousBand);
                previousBand = band;
            }

            _specs.Add(new ProcessRowSpec(entry, 0, false, false, false, StatusOf(entry), milestone));
        }

        return context;
    }

    private ProcessRowContext BuildGrouped(string filter)
    {
        _groups.Clear();
        _entries.Clear();
        foreach (var process in _snapshot.Processes)
        {
            if (filter.Length > 0 && !Matches(process, filter))
            {
                continue;
            }

            if (!_groups.TryGetValue(process.GroupKey, out var group))
            {
                _groups[process.GroupKey] = group = Rent(process, AllowExpand);
                _entries.Add(group);
            }

            group.Add(process, _read);
        }

        var trends = (_read.Active & ProcessColumns.Bit(ProcessColumn.MemoryTrend)) != 0;
        foreach (var group in _entries)
        {
            group.Complete(_read);
            if (trends)
            {
                // The application's own series (its members' total), not a sum of member trends: a process that
                // starts or exits moves it like it moves the group's memory.
                group.SetTrend(_trends.Group(group.Main.GroupKey));
            }
        }

        var showMilestones = ShowMilestoneRail;
        var context = Context(_entries, showExpanders: AllowExpand, sumSubtrees: false, showMilestoneRail: showMilestones);
        _entries.Sort(_compare);
        var previousBand = int.MinValue;
        var sortIndex = (int)SortColumn;
        var networkUnit = Formatter.NetworkUnit;
        foreach (var group in _entries)
        {
            var milestone = ProcessMilestone.None;
            if (showMilestones)
            {
                var band = ProcessMilestones.BandOf(SortColumn, group.Values[sortIndex], networkUnit);
                milestone = ProcessMilestones.MarkerFor(SortColumn, networkUnit, SortDescending, band, previousBand);
                previousBand = band;
            }

            var expandable = AllowExpand && group.Count > 1;
            var expanded = expandable && _expandedGroups.Contains(group.Main.GroupKey);
            _specs.Add(new ProcessRowSpec(group, 0, true, expandable, expanded, StatusOf(group), milestone));
            if (!expanded)
            {
                continue;
            }

            _members.Clear();
            foreach (var member in group.Members)
            {
                _members.Add(Single(member));
            }

            _members.Sort(_compare);
            foreach (var member in _members)
            {
                _specs.Add(new ProcessRowSpec(member, 1, false, false, false, StatusOf(member)));
            }
        }

        return context;
    }

    private ProcessRowContext BuildTree(string filter)
    {
        var processes = _snapshot.Processes;
        var byPid = IndexByPid(processes);

        // With a filter: the matches plus their ancestors, so a match is shown where it lives.
        HashSet<int>? included = null;
        if (filter.Length > 0)
        {
            included = [];
            foreach (var process in processes)
            {
                if (!Matches(process, filter))
                {
                    continue;
                }

                var guard = 0;
                for (ProcessInfo? node = process; node is not null && included.Add(node.ProcessId) &&
                     guard++ <= byPid.Count; node = _snapshot.ParentOf(node))
                {
                }
            }
        }

        var children = new Dictionary<int, List<ProcessAggregate>>();
        var roots = new List<ProcessAggregate>();
        _entries.Clear();
        foreach (var process in byPid.Values)
        {
            if (included is not null && !included.Contains(process.ProcessId))
            {
                continue;
            }

            var entry = Single(process);
            _entries.Add(entry);
            if (_snapshot.ParentOf(process) is { } parent &&
                (included is null || included.Contains(parent.ProcessId)))
            {
                if (!children.TryGetValue(parent.ProcessId, out var list))
                {
                    children[parent.ProcessId] = list = [];
                }

                list.Add(entry);
            }
            else
            {
                roots.Add(entry);
            }
        }

        var sumSubtrees = SumSubtrees;
        if (sumSubtrees)
        {
            var rolledUp = new HashSet<int>(_entries.Count);
            var visiting = new HashSet<int>();
            foreach (var root in roots)
            {
                RollUpTree(root, children, rolledUp, visiting);
            }

            if (rolledUp.Count < _entries.Count)
            {
                foreach (var entry in _entries)
                {
                    if (!rolledUp.Contains(entry.Main.ProcessId))
                    {
                        RollUpTree(entry, children, rolledUp, visiting);
                    }
                }
            }
        }

        var context = Context(_entries, showExpanders: true, sumSubtrees: sumSubtrees, showMilestoneRail: false);
        var visited = new HashSet<int>();
        roots.Sort(_compare);
        foreach (var root in roots)
        {
            AddTreeRows(root, 0, children, visited);
        }

        // Parent chains that loop back on themselves (pid reuse without start times) have no root: show them flat.
        if (visited.Count < _entries.Count)
        {
            var orphans = _entries.Where(e => !visited.Contains(e.Main.ProcessId)).ToList();
            orphans.Sort(_compare);
            foreach (var orphan in orphans)
            {
                AddTreeRows(orphan, 0, children, visited);
            }
        }

        return context;
    }

    private void RollUpTree(ProcessAggregate entry, Dictionary<int, List<ProcessAggregate>> children,
        HashSet<int> rolledUp, HashSet<int> visiting)
    {
        var pid = entry.Main.ProcessId;
        if (!rolledUp.Add(pid))
        {
            return;
        }

        visiting.Add(pid);
        if (children.TryGetValue(pid, out var list))
        {
            foreach (var child in list)
            {
                var childPid = child.Main.ProcessId;
                if (visiting.Contains(childPid))
                {
                    continue;
                }

                RollUpTree(child, children, rolledUp, visiting);
                entry.RollUpSubtree(child, _read);
            }
        }

        visiting.Remove(pid);
    }

    private void AddTreeRows(ProcessAggregate entry, int depth, Dictionary<int, List<ProcessAggregate>> children,
        HashSet<int> visited)
    {
        if (!visited.Add(entry.Main.ProcessId))
        {
            return;
        }

        var hasChildren = children.TryGetValue(entry.Main.ProcessId, out var list) && list.Count > 0;
        var expanded = hasChildren &&
            !_collapsedNodes.Contains((entry.Main.ProcessId, entry.Main.StartTimeTicks));
        _specs.Add(new ProcessRowSpec(entry, depth, false, hasChildren, expanded, StatusOf(entry)));
        if (!expanded)
        {
            // Collapsed descendants count as placed, so they are not shown again as orphans.
            MarkVisited(entry.Main.ProcessId, children, visited);
            return;
        }

        list!.Sort(_compare);
        foreach (var child in list)
        {
            AddTreeRows(child, depth + 1, children, visited);
        }
    }

    private static void MarkVisited(int processId, Dictionary<int, List<ProcessAggregate>> children,
        HashSet<int> visited)
    {
        if (!children.TryGetValue(processId, out var list))
        {
            return;
        }

        foreach (var child in list)
        {
            if (visited.Add(child.Main.ProcessId))
            {
                MarkVisited(child.Main.ProcessId, children, visited);
            }
        }
    }

    private static Dictionary<int, ProcessInfo> IndexByPid(IReadOnlyList<ProcessInfo> processes)
    {
        var byPid = new Dictionary<int, ProcessInfo>(processes.Count);
        foreach (var process in processes)
        {
            byPid.TryAdd(process.ProcessId, process);
        }

        return byPid;
    }

    private ProcessRowContext Context(List<ProcessAggregate> entries, bool showExpanders, bool sumSubtrees,
        bool showMilestoneRail)
    {
        var maxima = new double[ProcessColumns.Count];
        foreach (var entry in entries)
        {
            foreach (var column in BarColumns)
            {
                if ((_read.Active & ProcessColumns.Bit(column)) == 0)
                {
                    continue;
                }

                var value = entry.Values[(int)column];
                if (double.IsFinite(value) && value > maxima[(int)column])
                {
                    maxima[(int)column] = value;
                }
            }
        }

        return new ProcessRowContext(this, Formatter, _snapshot.Fields, Layout, showExpanders, sumSubtrees,
            showMilestoneRail, SortColumn, maxima, PackagePowerWatts, _read.Active, _snapshot.Time);
    }

    private ProcessStatus StatusOf(ProcessAggregate entry)
    {
        if ((_snapshot.Fields & ProcessFields.CpuTime) != 0 && entry.Values[(int)ProcessColumn.Cpu] >= HighCpuPercent)
        {
            return ProcessStatus.HighCpu;
        }

        // A group is new when its oldest process is: the application itself just started.
        if ((_snapshot.Fields & ProcessFields.StartTime) != 0 && entry.Main.StartTimeTicks > 0)
        {
            var age = _snapshot.Time.UtcTicks - entry.Main.StartTimeTicks;
            if (age >= 0 && age < NewProcessAge.Ticks)
            {
                return ProcessStatus.New;
            }
        }

        return ProcessStatus.None;
    }

    private int Compare(ProcessAggregate a, ProcessAggregate b)
    {
        var column = SortColumn;
        var i = (int)column;
        int result;
        if (column == ProcessColumn.Name)
        {
            result = string.Compare(a.Main.Name, b.Main.Name, StringComparison.OrdinalIgnoreCase);
        }
        else if (ProcessColumns.Spec(column).IsText)
        {
            // Unknown text sorts like the smallest value, as unknown numbers do.
            result = string.Compare(a.Texts[i], b.Texts[i], StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            result = Known(a.Values[i]).CompareTo(Known(b.Values[i]));
        }

        if (SortDescending)
        {
            result = -result;
        }

        return result != 0 ? result : a.Main.ProcessId.CompareTo(b.Main.ProcessId);
    }

    // NaN (first sample, unreadable) sorts as the smallest value, so unknown never tops the list.
    private static double Known(double value) => double.IsNaN(value) ? double.NegativeInfinity : value;

    private static bool Matches(ProcessInfo process, string filter) =>
        process.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        StartsWithPid(process.ProcessId, filter) ||
        (process.ExecutablePath?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (process.UserName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool StartsWithPid(int processId, string filter)
    {
        Span<char> digits = stackalloc char[11];
        return processId.TryFormat(digits, out var written, provider: CultureInfo.InvariantCulture) &&
            digits[..written].StartsWith(filter, StringComparison.Ordinal);
    }
}
