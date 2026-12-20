using System.Globalization;
using Helm.App.Formatting;
using Helm.Core.Processes;
using Helm.Core.Sensors;

// The column model is used by the table, the details drawer, the settings form and the views, so it lives in the
// view-model root namespace like the table itself (settings keys reference it as ViewModels.ProcessColumns).
namespace Helm.App.ViewModels;

/// <summary>
/// A column of the process list. Persisted by key (<see cref="ProcessColumns.Key"/>), never by number; members are
/// appended so the numbers stay stable for anything that indexes by them in memory.
/// </summary>
public enum ProcessColumn
{
    Name,
    Pid,
    Cpu,

    /// <summary>Private (non-shared, committed) memory.</summary>
    Memory,

    /// <summary>Resident memory (working set / RSS).</summary>
    WorkingSet,
    Threads,
    Handles,

    /// <summary>I/O read bytes per second.</summary>
    IoRead,

    /// <summary>I/O write bytes per second.</summary>
    IoWrite,
    User,

    /// <summary>Image path name (the executable).</summary>
    Path,

    // Appended 2026-10-11: the Task-Manager-level columns.
    Status,
    SessionId,
    CpuTime,
    PeakWorkingSet,
    WorkingSetDelta,

    /// <summary>Arrow up / down / flat by the private-memory slope over the last samples (<see cref="MemoryTrendTracker"/>).</summary>
    MemoryTrend,
    CommitSize,
    PagedPool,
    NonPagedPool,

    /// <summary>Page faults per second.</summary>
    PageFaults,
    BasePriority,
    UserObjects,
    GdiObjects,

    /// <summary>
    /// I/O read + write bytes per second: storage I/O on Linux and macOS (Task Manager's "Disk"), all I/O through any
    /// handle on Windows (titled "I/O" there, <see cref="ProcessColumns.DiskWording"/>).
    /// </summary>
    Disk,

    /// <summary>I/O other bytes per second.</summary>
    IoOther,
    IoReadOperations,
    IoWriteOperations,
    IoOtherOperations,

    /// <summary>Network receive + send per second.</summary>
    Network,
    Gpu,
    GpuEngine,
    GpuDedicatedMemory,
    GpuSharedMemory,
    CommandLine,
    Platform,
    Elevated,
    Description,

    /// <summary>Estimated CPU power of the process: its CPU share × the CPU package power.</summary>
    Power,

    // Appended: Task Manager's cumulative Details columns (since the process started).
    IoReadBytesTotal,
    IoWriteBytesTotal,
    IoOtherBytesTotal,
    IoReadsTotal,
    IoWritesTotal,
    IoOthersTotal,
    PageFaultsTotal,

    // Appended 2026-11-27: when and by whom a process was started.

    /// <summary>Wall-clock time since the process started (not CPU time).</summary>
    RunningTime,

    /// <summary>When the process started.</summary>
    StartTime,

    /// <summary>The parent process ("explorer.exe · 4120", or "4120 · exited").</summary>
    Parent,

    /// <summary>The user logged on to the process's session (who started it, also behind su/sudo or a service account).</summary>
    SessionUser,

    /// <summary>Windows services hosted by the process, or its systemd unit on Linux.</summary>
    Service,
}

/// <summary>The groups of the column chooser.</summary>
public enum ProcessColumnSection
{
    Usage,
    Memory,
    Io,
    Identity,
    Advanced,
}

/// <summary>How a column's value is turned into text.</summary>
public enum ProcessCellFormat
{
    /// <summary>A string (name, path, user).</summary>
    Text,

    /// <summary>An identifier printed as is ("4120"): pid, session, priority.</summary>
    Id,

    /// <summary>A count with digit groups ("2 318").</summary>
    Count,
    Bytes,

    /// <summary>A byte change with its sign ("+1.2 MiB").</summary>
    SignedBytes,

    /// <summary>The memory trend: an arrow by the delta, the delta's size as text.</summary>
    Trend,
    ByteRate,

    /// <summary>A network rate in the user's unit (bit/s or B/s).</summary>
    NetworkRate,
    Percent,

    /// <summary>CPU time in seconds, shown as hours:minutes:seconds.</summary>
    Duration,

    /// <summary>Events per second (faults, I/O operations).</summary>
    PerSecond,
    Watt,

    /// <summary><see cref="Core.Processes.ProcessStatus"/> as a word.</summary>
    Status,

    /// <summary><see cref="ProcessArchitecture"/> as a short name.</summary>
    Platform,

    /// <summary>Yes / No.</summary>
    YesNo,

    /// <summary>Wall-clock seconds as "4:12:05", or "3 d 04:12" from a day on.</summary>
    Elapsed,

    /// <summary>A moment in UTC ticks, in local time with the date when it was not today ("Oct 9 14:03:12").</summary>
    Moment,
}

/// <summary>What an application row (several processes) shows in a column.</summary>
public enum ProcessColumnAggregate
{
    /// <summary>The value of the group's main process (the one that started first): name, pid.</summary>
    Main,

    /// <summary>Additive: the sum of the members that report it.</summary>
    Sum,

    /// <summary>The members' common value, or a dash when they differ (user, path, status).</summary>
    Shared,

    /// <summary>Not additive and not shared: a dash on group rows (peak working set, GPU engine).</summary>
    None,
}

/// <summary>Which metric colour the inline bar under a value uses; none for most columns.</summary>
public enum ProcessCellBar
{
    None,
    Cpu,
    Memory,
    Disk,
    Network,
    Gpu,
}

/// <summary>Text emphasis of a column: values primary, supporting facts secondary, ids and paths muted.</summary>
public enum ProcessCellTone
{
    Primary,
    Secondary,
    Muted,
}

/// <summary>Direction of a process's private memory over its last samples (<see cref="MemoryTrendTracker"/>).</summary>
public enum ProcessTrend
{
    /// <summary>Unknown: the platform does not report private memory for it.</summary>
    Unknown,
    Flat,
    Up,
    Down,

    /// <summary>Seen in fewer than <see cref="MemoryTrendTracker.MinimumSamples"/> samples: too new for a trend.</summary>
    New,
}

/// <summary>The facts of one column. One instance per column, in <see cref="ProcessColumns"/>.</summary>
public sealed class ProcessColumnSpec
{
    internal ProcessColumnSpec(ProcessColumn column, string key, string title, string displayName,
        ProcessColumnSection section, ProcessFields field, ProcessCellFormat format, ProcessColumnAggregate aggregate,
        double width)
    {
        Column = column;
        Key = key;
        Title = title;
        DisplayName = displayName;
        Section = section;
        Field = field;
        Format = format;
        Aggregate = aggregate;
        Width = width;
    }

    public ProcessColumn Column { get; }

    /// <summary>Settings key, stable forever.</summary>
    public string Key { get; }

    /// <summary>Upper-case header title, short enough for the column.</summary>
    public string Title { get; }

    /// <summary>Name in the column chooser and the details drawer.</summary>
    public string DisplayName { get; }

    public ProcessColumnSection Section { get; }

    /// <summary>The field a platform must fill for the column to show values; <see cref="ProcessFields.None"/> for always.</summary>
    public ProcessFields Field { get; }

    /// <summary>The value lives in <see cref="ProcessInfo.Extended"/>: a dash when the snapshot has none.</summary>
    public bool NeedsExtended { get; init; }

    public ProcessCellFormat Format { get; }

    public ProcessColumnAggregate Aggregate { get; }

    /// <summary>Fixed width, or NaN for the flexible text columns (name, path, command line).</summary>
    public double Width { get; }

    /// <summary>Smallest width of a flexible column.</summary>
    public double MinWidth { get; init; }

    /// <summary>Share of the spare width a flexible column takes.</summary>
    public double FlexWeight { get; init; }

    public ProcessCellBar Bar { get; init; }

    public ProcessCellTone Tone { get; init; } = ProcessCellTone.Primary;

    /// <summary>Reading it costs real time; the runtime reads it only while the column is shown.</summary>
    public bool IsExpensive { get; init; }

    /// <summary>What the column means, for tooltips ("Estimated: …").</summary>
    public string? Note { get; init; }

    public bool IsText => Format == ProcessCellFormat.Text;

    /// <summary>Numbers are right-aligned and sort descending first; text and words sort ascending first.</summary>
    public bool IsNumeric => Format is not (ProcessCellFormat.Text or ProcessCellFormat.Status or
        ProcessCellFormat.Platform or ProcessCellFormat.YesNo);

    public bool IsFlexible => double.IsNaN(Width);
}

/// <summary>
/// Column keys as stored in <see cref="Runtime.Settings.DisplaySettings.ProcessColumns"/>, titles, sections, units,
/// group behaviour, and which <see cref="ProcessFields"/> a column needs. The one place that knows these facts; the
/// table, the details drawer, the column chooser and the settings form all read them from here.
/// </summary>
public static class ProcessColumns
{
    private const string Sep = " · ";

    /// <summary>The "I/O" wording of the Disk column on Windows, where the counters include every handle.</summary>
    private static readonly bool IoCountsEverything = OperatingSystem.IsWindows();

    /// <summary>Specs in declaration order: within a section, the order of the chooser and the drawer.</summary>
    private static readonly ProcessColumnSpec[] Declared = CreateSpecs();

    /// <summary>Specs indexed by <see cref="ProcessColumn"/>.</summary>
    private static readonly ProcessColumnSpec[] Specs = IndexByColumn(Declared);

    /// <summary>Columns whose value lives in <see cref="ProcessInfo.Extended"/>.</summary>
    private static readonly ulong ExtendedColumns = Mask(static s => s.NeedsExtended);

    /// <summary>Every column (<see cref="Bit"/> mask).</summary>
    public static ulong AllColumns { get; } = Mask(static _ => true);

    /// <summary>Text columns (<see cref="Bit"/> mask).</summary>
    public static ulong TextColumns { get; } = Mask(static s => s.IsText);

    /// <summary>Every column, grouped by section, in the order the chooser and the drawer list them.</summary>
    public static IReadOnlyList<ProcessColumn> All { get; } = CreateOrder();

    /// <summary>Number of <see cref="ProcessColumn"/> members (array sizes).</summary>
    public static int Count => Specs.Length;

    /// <summary>The settings default: name, pid, CPU and memory.</summary>
    public static IReadOnlyList<ProcessColumn> Defaults { get; } =
        [ProcessColumn.Name, ProcessColumn.Pid, ProcessColumn.Cpu, ProcessColumn.Memory];

    /// <summary>Sections in chooser order.</summary>
    public static IReadOnlyList<ProcessColumnSection> Sections { get; } =
    [
        ProcessColumnSection.Usage, ProcessColumnSection.Memory, ProcessColumnSection.Io,
        ProcessColumnSection.Identity, ProcessColumnSection.Advanced,
    ];

    public static ProcessColumnSpec Spec(ProcessColumn column) => Specs[(int)column];

    /// <summary>Settings key ("name", "pid", "cpu", "memory", "working-set", "gdi-objects", …).</summary>
    public static string Key(ProcessColumn column) => Spec(column).Key;

    /// <summary>Parses a settings key (case-insensitive); unknown keys are ignored by callers.</summary>
    public static bool TryParse(string? key, out ProcessColumn column)
    {
        var trimmed = key?.Trim();
        foreach (var spec in Specs)
        {
            if (string.Equals(spec.Key, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                column = spec.Column;
                return true;
            }
        }

        column = default;
        return false;
    }

    /// <summary>Upper-case header title.</summary>
    public static string Title(ProcessColumn column) => Spec(column).Title;

    /// <summary>Name in the column chooser.</summary>
    public static string DisplayName(ProcessColumn column) => Spec(column).DisplayName;

    /// <summary>The field a platform must fill for the column to show values; <see cref="ProcessFields.None"/> for always.</summary>
    public static ProcessFields RequiredField(ProcessColumn column) => Spec(column).Field;

    /// <summary>Numbers are right-aligned and sort descending first; text sorts ascending first.</summary>
    public static bool IsNumeric(ProcessColumn column) => Spec(column).IsNumeric;

    /// <summary>"Usage", "Memory", "I/O", "Identity", "Advanced".</summary>
    public static string SectionTitle(ProcessColumnSection section) => section switch
    {
        ProcessColumnSection.Usage => "Usage",
        ProcessColumnSection.Memory => "Memory",
        ProcessColumnSection.Io => "I/O",
        ProcessColumnSection.Identity => "Identity",
        ProcessColumnSection.Advanced => "Advanced",
        _ => throw new ArgumentOutOfRangeException(nameof(section), section, null),
    };

    /// <summary>The bit of a column in a column mask (at most 64 columns).</summary>
    public static ulong Bit(ProcessColumn column) => 1UL << (int)column;

    /// <summary>
    /// Whether <paramref name="process"/> has a real value in <paramref name="column"/>: the platform reads the field
    /// (<paramref name="fields"/>), it was readable for this process, and the extended record exists when needed.
    /// </summary>
    public static bool IsAvailable(ProcessColumn column, ProcessInfo process, ProcessFields fields)
    {
        ArgumentNullException.ThrowIfNull(process);
        var spec = Spec(column);
        return (fields & spec.Field) == spec.Field && process.Has(spec.Field) &&
            (!spec.NeedsExtended || process.Extended is not null);
    }

    /// <summary>
    /// The numeric value of a column for one process, NaN when unavailable (or still unknown, like CPU on the first
    /// sample). Text columns return NaN. Status, platform and elevation return their code.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="process">The process.</param>
    /// <param name="snapshot">The list it came from: its fields, and its time ("now" for the running time).</param>
    /// <param name="packagePowerWatts">CPU package power for the power estimate, or NaN.</param>
    public static double Value(ProcessColumn column, ProcessInfo process, ProcessSnapshot snapshot,
        double packagePowerWatts)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return IsAvailable(column, process, snapshot.Fields)
            ? ReadValue(column, process, snapshot, packagePowerWatts)
            : double.NaN;
    }

    /// <summary>
    /// Columns whose value <paramref name="process"/> has, among <paramref name="supported"/> (the columns the
    /// snapshot's fields allow, <see cref="SupportedColumns"/>): without the ones it could not read and, when it has
    /// no extended record, without those that need one. The per-process form of <see cref="IsAvailable"/>.
    /// </summary>
    public static ulong AvailableColumns(ProcessInfo process, ulong supported)
    {
        ArgumentNullException.ThrowIfNull(process);
        var available = supported;
        if (process.Unavailable != ProcessFields.None)
        {
            foreach (var spec in Specs)
            {
                if ((spec.Field & process.Unavailable) != 0)
                {
                    available &= ~Bit(spec.Column);
                }
            }
        }

        return process.Extended is null ? available & ~ExtendedColumns : available;
    }

    /// <summary>Columns the platform can fill with <paramref name="fields"/> (each column's field is among them).</summary>
    public static ulong SupportedColumns(ProcessFields fields)
    {
        var mask = 0UL;
        foreach (var spec in Specs)
        {
            if ((fields & spec.Field) == spec.Field)
            {
                mask |= Bit(spec.Column);
            }
        }

        return mask;
    }

    /// <summary>A column's value without the availability check (callers checked <see cref="AvailableColumns"/>).</summary>
    internal static double ReadValue(ProcessColumn column, ProcessInfo process, ProcessSnapshot snapshot,
        double packagePowerWatts)
    {
        var x = process.Extended;
        return column switch
        {
            ProcessColumn.Pid => process.ProcessId,
            // A start time of 0 is "not read", not 1 January 0001.
            ProcessColumn.StartTime => process.StartTimeTicks > 0 ? process.StartTimeTicks : double.NaN,
            ProcessColumn.RunningTime => process.StartTimeTicks > 0
                // A start a moment after the list's time (clocks read apart) is a process that just started.
                ? Math.Max(0, snapshot.Time.UtcTicks - process.StartTimeTicks) / (double)TimeSpan.TicksPerSecond
                : double.NaN,
            ProcessColumn.Cpu => process.CpuPercent,
            ProcessColumn.Memory => process.PrivateBytes,
            ProcessColumn.WorkingSet => process.WorkingSetBytes,
            ProcessColumn.Threads => process.ThreadCount,
            ProcessColumn.Handles => process.HandleCount,
            ProcessColumn.IoRead => process.IoReadRate,
            ProcessColumn.IoWrite => process.IoWriteRate,
            ProcessColumn.Disk => process.IoReadRate + process.IoWriteRate,
            ProcessColumn.Power => double.IsFinite(packagePowerWatts) && packagePowerWatts >= 0
                ? process.CpuPercent / 100 * packagePowerWatts
                : double.NaN,
            ProcessColumn.Status => (double)x!.Status,
            ProcessColumn.SessionId => x!.SessionId,
            ProcessColumn.CpuTime => x!.CpuTime.TotalSeconds,
            ProcessColumn.PeakWorkingSet => x!.PeakWorkingSetBytes,
            ProcessColumn.WorkingSetDelta => x!.WorkingSetDelta,
            // Filled by the table from its MemoryTrendTracker: a trend needs several samples, not one record.
            ProcessColumn.MemoryTrend => double.NaN,
            ProcessColumn.CommitSize => x!.CommitBytes,
            ProcessColumn.PagedPool => x!.PagedPoolBytes,
            ProcessColumn.NonPagedPool => x!.NonPagedPoolBytes,
            ProcessColumn.PageFaults => x!.PageFaultRate,
            ProcessColumn.BasePriority => x!.BasePriority,
            ProcessColumn.UserObjects => x!.UserObjects,
            ProcessColumn.GdiObjects => x!.GdiObjects,
            ProcessColumn.IoOther => x!.IoOtherRate,
            ProcessColumn.IoReadOperations => x!.IoReadOperationRate,
            ProcessColumn.IoWriteOperations => x!.IoWriteOperationRate,
            ProcessColumn.IoOtherOperations => x!.IoOtherOperationRate,
            ProcessColumn.IoReadBytesTotal => x!.IoReadBytesTotal,
            ProcessColumn.IoWriteBytesTotal => x!.IoWriteBytesTotal,
            ProcessColumn.IoOtherBytesTotal => x!.IoOtherBytesTotal,
            ProcessColumn.IoReadsTotal => x!.IoReadOperationsTotal,
            ProcessColumn.IoWritesTotal => x!.IoWriteOperationsTotal,
            ProcessColumn.IoOthersTotal => x!.IoOtherOperationsTotal,
            ProcessColumn.PageFaultsTotal => x!.PageFaultsTotal,
            ProcessColumn.Network => x!.NetworkReceiveRate + x.NetworkSendRate,
            ProcessColumn.Gpu => x!.GpuPercent,
            ProcessColumn.GpuDedicatedMemory => x!.GpuDedicatedBytes,
            ProcessColumn.GpuSharedMemory => x!.GpuSharedBytes,
            ProcessColumn.Platform => x!.Architecture == ProcessArchitecture.Unknown ? double.NaN : (double)x.Architecture,
            ProcessColumn.Elevated => x!.IsElevated is { } elevated ? elevated ? 1 : 0 : double.NaN,
            _ => double.NaN,
        };
    }

    /// <summary>The text of a text column for one process, or null when unknown / not a text column.</summary>
    /// <param name="column">The column.</param>
    /// <param name="process">The process.</param>
    /// <param name="snapshot">The list it came from: its fields, and the other processes (the parent).</param>
    public static string? Text(ProcessColumn column, ProcessInfo process, ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return IsAvailable(column, process, snapshot.Fields) ? ReadText(column, process, snapshot) : null;
    }

    /// <summary>A text column's text without the availability check; null when empty.</summary>
    internal static string? ReadText(ProcessColumn column, ProcessInfo process, ProcessSnapshot snapshot)
    {
        var text = column switch
        {
            ProcessColumn.Name => process.Name,
            ProcessColumn.User => process.UserName,
            ProcessColumn.Path => process.ExecutablePath,
            ProcessColumn.CommandLine => process.CommandLine,
            ProcessColumn.Description => process.Extended?.Description,
            ProcessColumn.GpuEngine => process.Extended?.GpuEngine,
            ProcessColumn.Parent => ParentText(process, snapshot),
            ProcessColumn.SessionUser => process.Extended?.SessionUserName,
            ProcessColumn.Service => process.Extended?.Services,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>
    /// The parent of a process as the table and the drawer show it: "explorer.exe · 4120"; "4120 · exited" when that
    /// process is gone (or its pid now belongs to a later process); null when no parent is reported.
    /// </summary>
    public static string? ParentText(ProcessInfo process, ProcessSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(snapshot);
        if ((snapshot.Fields & ProcessFields.ParentProcessId) == 0 || process.ParentProcessId <= 0 ||
            process.ParentProcessId == process.ProcessId)
        {
            return null;
        }

        var pid = process.ParentProcessId.ToString(CultureInfo.InvariantCulture);
        return snapshot.ParentOf(process) is { } parent
            ? parent.Name.Length > 0 ? parent.Name + Sep + pid : pid
            : pid + Sep + "exited";
    }

    /// <summary>
    /// A cell's text: the value in the column's unit, or a dash when unavailable. Text columns pass
    /// <paramref name="text"/>; numeric columns <paramref name="value"/>.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="value">The value (numeric columns).</param>
    /// <param name="text">The text (text columns).</param>
    /// <param name="formatter">Units per the display settings.</param>
    /// <param name="now">The reference "today" of moments (the snapshot's time): a start today shows no date.</param>
    public static string Format(ProcessColumn column, double value, string? text, ValueFormatter formatter,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        var spec = Spec(column);
        if (spec.IsText)
        {
            return text ?? SensorFormatter.NotAvailable;
        }

        if (double.IsNaN(value))
        {
            return SensorFormatter.NotAvailable;
        }

        return spec.Format switch
        {
            ProcessCellFormat.Id => ((long)value).ToString(CultureInfo.InvariantCulture),
            ProcessCellFormat.Count => ValueFormatter.FormatCount((long)value),
            ProcessCellFormat.Bytes => formatter.Format(value, SensorUnit.Byte).ToString(),
            ProcessCellFormat.SignedBytes => Signed(value, formatter),
            ProcessCellFormat.Trend => TrendRate(value, formatter, withSign: true),
            ProcessCellFormat.ByteRate => formatter.Format(value, SensorUnit.BytePerSecond).ToString(),
            ProcessCellFormat.NetworkRate => formatter.FormatNetworkRate(value).ToString(),
            ProcessCellFormat.Percent => formatter.Format(value, SensorUnit.Percent).ToString(),
            ProcessCellFormat.Duration => CpuTime(value),
            ProcessCellFormat.PerSecond => PerSecond(value),
            ProcessCellFormat.Watt => formatter.Format(value, SensorUnit.Watt).ToString(),
            ProcessCellFormat.Status => StatusName((Core.Processes.ProcessStatus)(int)value),
            ProcessCellFormat.Platform => PlatformName((ProcessArchitecture)(int)value),
            ProcessCellFormat.YesNo => value != 0 ? "Yes" : "No",
            ProcessCellFormat.Elapsed => Elapsed(value),
            ProcessCellFormat.Moment => Moment(value, now),
            _ => value.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Running time: "0:00:42", "4:12:05" under a day (like CPU time), "3 d 04:12" from a day on, where seconds no
    /// longer matter and hours would grow past readability.
    /// </summary>
    internal static string Elapsed(double seconds)
    {
        var total = (long)Math.Max(0, Math.Floor(seconds));
        const long Day = 24 * 3600;
        return total < Day
            ? CpuTime(total)
            : string.Create(CultureInfo.InvariantCulture, $"{total / Day} d {total % Day / 3600:00}:{total / 60 % 60:00}");
    }

    private static string Moment(double utcTicks, DateTimeOffset now)
    {
        // A value outside the calendar is a broken reading, not a date to print.
        if (!(utcTicks >= DateTime.MinValue.Ticks && utcTicks <= DateTime.MaxValue.Ticks))
        {
            return SensorFormatter.NotAvailable;
        }

        return ValueFormatter.FormatMoment(new DateTimeOffset((long)utcTicks, TimeSpan.Zero), now);
    }

    /// <summary>A private-memory rate per minute: "+2.4 MiB/min" (signed) or "2.4 MiB/min"; a dash when unknown.</summary>
    public static string TrendRate(double bytesPerSecond, ValueFormatter formatter, bool withSign = false)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        if (!double.IsFinite(bytesPerSecond))
        {
            return SensorFormatter.NotAvailable;
        }

        var perMinute = bytesPerSecond * 60;
        return (withSign ? Signed(perMinute, formatter) : formatter.Format(Math.Abs(perMinute), SensorUnit.Byte).ToString()) +
            "/min";
    }

    /// <summary>
    /// The tooltip of the memory trend: the rate, the span and samples it rests on, and what counts as steady; or why
    /// there is no trend yet.
    /// </summary>
    public static string TrendToolTip(in MemoryTrendReading trend, ValueFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        switch (trend.Trend)
        {
            case ProcessTrend.Unknown:
                return "Private memory trend: not known (private memory is not readable for it).";
            case ProcessTrend.New:
                return string.Create(CultureInfo.InvariantCulture,
                    $"New: a trend needs {MemoryTrendTracker.MinimumSamples} samples of private memory ({trend.Samples} so far).");
        }

        var verb = trend.Trend switch
        {
            ProcessTrend.Up => "Growing",
            ProcessTrend.Down => "Shrinking",
            _ => "Steady",
        };
        var over = string.Create(CultureInfo.InvariantCulture,
            $" over the last {ValueFormatter.FormatSpan(trend.Span)} ({trend.Samples} samples)");
        return verb + ": private memory " + TrendRate(trend.BytesPerSecond, formatter, withSign: true) + over +
            (trend.Trend == ProcessTrend.Flat
                ? "; below " + TrendRate(trend.ThresholdBytesPerSecond, formatter) + " (or not consistent) reads steady."
                : ".");
    }

    /// <summary>
    /// Why the network column shows a dash: the session's diagnostic about traffic when it has one, else what the
    /// platform (<see cref="Helm.Runtime.IHelmSession.PlatformName"/>) needs. Shared by the process table, the details
    /// drawer and the Network activity page.
    /// </summary>
    public static string TrafficUnavailableText(string? platformName, IReadOnlyList<string>? diagnostics = null)
    {
        foreach (var line in diagnostics ?? [])
        {
            // Only a line about traffic: other network messages (a log that cannot be saved) are not why.
            if (line.Contains("traffic", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }
        }

        return platformName switch
        {
            "windows" => "Per-app traffic needs HELM running as administrator (or the HELM service) on Windows: it is " +
                "read with kernel tracing.",
            "linux" => "Per-app traffic is not measured here: HELM reads it from the kernel's socket diagnostics, " +
                "which are not available to it.",
            "macos" => "Per-app traffic is not measured on macOS in this version.",
            _ => "Per-app traffic is not measured on this platform.",
        };
    }

    /// <summary>
    /// Title, chooser name and note of the Disk column. Where the counters include every handle (Windows: files,
    /// devices, pipes and network), it is "I/O", not "Disk", so a download never reads as disk activity.
    /// </summary>
    internal static (string Title, string DisplayName, string Note) DiskWording(bool countsAllIo) => countsAllIo
        ? ("I/O", "I/O (read + write)",
            "Bytes read and written per second through any handle: files, devices, pipes and network (Windows " +
            "counts all I/O, not only the disk).")
        : ("DISK", "Disk", "Bytes read from and written to storage per second.");

    /// <summary>The tooltip of the power estimate.</summary>
    public static string PowerToolTip(double cpuPercent, double packagePowerWatts, ValueFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        if (!double.IsFinite(packagePowerWatts))
        {
            return "Estimated power needs a CPU package power sensor, which this machine does not report.";
        }

        return "Estimated: " + formatter.Format(cpuPercent, SensorUnit.Percent) + " of the CPU × " +
            formatter.Format(packagePowerWatts, SensorUnit.Watt) + " CPU package power" + Sep +
            "CPU only, no GPU or other devices.";
    }

    public static string StatusName(Core.Processes.ProcessStatus status) => status switch
    {
        Core.Processes.ProcessStatus.Running => "Running",
        Core.Processes.ProcessStatus.Suspended => "Suspended",
        Core.Processes.ProcessStatus.Zombie => "Zombie",
        _ => SensorFormatter.NotAvailable,
    };

    public static string PlatformName(ProcessArchitecture architecture) => architecture switch
    {
        ProcessArchitecture.X86 => "x86",
        ProcessArchitecture.X64 => "x64",
        ProcessArchitecture.Arm => "ARM",
        ProcessArchitecture.Arm64 => "ARM64",
        _ => SensorFormatter.NotAvailable,
    };

    /// <summary>
    /// CPU time as hours:minutes:seconds ("0:02:35", "33:10:00"), as Task Manager shows it: fixed width per digit
    /// count, so a column of them lines up.
    /// </summary>
    private static string CpuTime(double seconds)
    {
        var total = (long)Math.Max(0, Math.Floor(seconds));
        return string.Create(CultureInfo.InvariantCulture, $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}");
    }

    /// <summary>
    /// Events per second as a count: "0.4/s", "46/s", "3 490/s". SI prefixes ("3.49 k/s") read badly for faults and
    /// I/O operations, which users compare by order of magnitude.
    /// </summary>
    private static string PerSecond(double value) =>
        (Math.Abs(value) < 10 && value != Math.Floor(value)
            ? value.ToString("0.0", CultureInfo.InvariantCulture)
            : ValueFormatter.FormatCount((long)Math.Round(value))) + "/s";

    private static string Signed(double bytes, ValueFormatter formatter)
    {
        var text = formatter.Format(Math.Abs(bytes), SensorUnit.Byte).ToString();
        return bytes > 0 ? "+" + text : bytes < 0 ? "−" + text : text;
    }

    private static List<ProcessColumn> CreateOrder()
    {
        var order = new List<ProcessColumn> { ProcessColumn.Name };
        foreach (var section in new[]
                 {
                     ProcessColumnSection.Usage, ProcessColumnSection.Memory, ProcessColumnSection.Io,
                     ProcessColumnSection.Identity, ProcessColumnSection.Advanced,
                 })
        {
            foreach (var spec in Declared)
            {
                if (spec.Section == section && spec.Column != ProcessColumn.Name)
                {
                    order.Add(spec.Column);
                }
            }
        }

        return order;
    }

    private static ProcessColumnSpec[] CreateSpecs()
    {
        const ProcessColumnAggregate Sum = ProcessColumnAggregate.Sum;
        const ProcessColumnAggregate Shared = ProcessColumnAggregate.Shared;
        const ProcessColumnAggregate None = ProcessColumnAggregate.None;
        const ProcessColumnSection Usage = ProcessColumnSection.Usage;
        const ProcessColumnSection Memory = ProcessColumnSection.Memory;
        const ProcessColumnSection Io = ProcessColumnSection.Io;
        const ProcessColumnSection Identity = ProcessColumnSection.Identity;
        const ProcessColumnSection Advanced = ProcessColumnSection.Advanced;
        const double Flex = double.NaN;
        var disk = DiskWording(IoCountsEverything);
        var ioNote = IoCountsEverything ? " (all I/O on Windows: files, devices, pipes and network)." : " (storage I/O).";

        // Declared in section order: within a section, the order here is the chooser's and the drawer's order.
        ProcessColumnSpec[] specs =
        [
            new(ProcessColumn.Name, "name", "NAME", "Name", Identity, ProcessFields.None, ProcessCellFormat.Text,
                ProcessColumnAggregate.Main, Flex) { MinWidth = 120, FlexWeight = 1 },

            // Usage.
            new(ProcessColumn.Cpu, "cpu", "CPU", "CPU", Usage, ProcessFields.CpuTime, ProcessCellFormat.Percent, Sum,
                72) { Bar = ProcessCellBar.Cpu, Note = "Share of the whole machine (all logical processors = 100 %)." },
            new(ProcessColumn.CpuTime, "cpu-time", "CPU TIME", "CPU time", Usage, ProcessFields.CpuTime,
                ProcessCellFormat.Duration, Sum, 92)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "CPU time used since the process started.",
            },
            new(ProcessColumn.RunningTime, "running-time", "RUNNING", "Running time", Usage, ProcessFields.StartTime,
                ProcessCellFormat.Elapsed, ProcessColumnAggregate.Main, 92)
            {
                Tone = ProcessCellTone.Secondary,
                Note = "Wall-clock time since the process started (CPU time is only the time it computed). An " +
                    "application shows its oldest process.",
            },
            new(ProcessColumn.Gpu, "gpu", "GPU", "GPU", Usage, ProcessFields.Gpu, ProcessCellFormat.Percent, Sum, 64)
            {
                NeedsExtended = true, Bar = ProcessCellBar.Gpu,
                Note = "Use of the busiest GPU engine (like Task Manager's GPU column).",
            },
            new(ProcessColumn.GpuEngine, "gpu-engine", "GPU ENGINE", "GPU engine", Usage, ProcessFields.Gpu,
                ProcessCellFormat.Text, None, 96)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "The busiest GPU engine.",
            },
            new(ProcessColumn.Disk, "disk", disk.Title, disk.DisplayName, Usage, ProcessFields.IoBytes,
                ProcessCellFormat.ByteRate, Sum, 84) { Bar = ProcessCellBar.Disk, Note = disk.Note },
            new(ProcessColumn.Network, "network", "NETWORK", "Network", Usage, ProcessFields.Network,
                ProcessCellFormat.NetworkRate, Sum, 92)
            {
                NeedsExtended = true, Bar = ProcessCellBar.Network, Note = "Network receive + send per second.",
            },
            new(ProcessColumn.Power, "power", "POWER EST.", "Power usage (est.)", Usage, ProcessFields.CpuTime,
                ProcessCellFormat.Watt, Sum, 84)
            {
                Tone = ProcessCellTone.Secondary,
                Note = "Estimated: the process's CPU share × the CPU package power. CPU only.",
            },

            // Memory.
            new(ProcessColumn.Memory, "memory", "MEMORY", "Memory (private)", Memory, ProcessFields.PrivateBytes,
                ProcessCellFormat.Bytes, Sum, 84)
            {
                Bar = ProcessCellBar.Memory,
                Note = "Private commit: memory only this process uses and has committed (non-shared).",
            },
            new(ProcessColumn.MemoryTrend, "memory-trend", "TREND", "Memory trend", Memory,
                ProcessFields.PrivateBytes, ProcessCellFormat.Trend, None, 128)
            {
                Note = "Private memory growing (up), shrinking (down) or steady over the last process samples; " +
                    "an application's trend follows the total of its processes, including ones that start or exit.",
            },
            new(ProcessColumn.WorkingSet, "working-set", "WORKING SET", "Working set", Memory,
                ProcessFields.WorkingSet, ProcessCellFormat.Bytes, Sum, 96) { Note = "Resident memory." },
            new(ProcessColumn.PeakWorkingSet, "peak-working-set", "PEAK WS", "Peak working set", Memory,
                ProcessFields.PeakWorkingSet, ProcessCellFormat.Bytes, None, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "The largest working set the process ever had.",
            },
            new(ProcessColumn.WorkingSetDelta, "working-set-delta", "WS DELTA", "Working set delta", Memory,
                ProcessFields.WorkingSet, ProcessCellFormat.SignedBytes, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Change of the working set since the last sample.",
            },
            new(ProcessColumn.CommitSize, "commit", "COMMIT", "Commit size", Memory, ProcessFields.CommitBytes,
                ProcessCellFormat.Bytes, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = IoCountsEverything
                    ? "Commit charge: private memory the process has committed, including what is paged out."
                    : "Virtual size on Linux and macOS.",
            },
            new(ProcessColumn.PagedPool, "paged-pool", "PAGED", "Paged pool", Memory, ProcessFields.PoolBytes,
                ProcessCellFormat.Bytes, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Kernel paged pool charged to it.",
            },
            new(ProcessColumn.NonPagedPool, "nonpaged-pool", "NP POOL", "NP pool", Memory, ProcessFields.PoolBytes,
                ProcessCellFormat.Bytes, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Kernel non-paged pool charged to it.",
            },
            new(ProcessColumn.PageFaults, "page-faults", "FAULTS/S", "Page faults/s", Memory, ProcessFields.PageFaults,
                ProcessCellFormat.PerSecond, Sum, 80)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Page faults per second.",
            },
            new(ProcessColumn.PageFaultsTotal, "page-faults-total", "FAULTS", "Page faults", Memory,
                ProcessFields.PageFaults, ProcessCellFormat.Count, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Page faults since the process started.",
            },
            new(ProcessColumn.GpuDedicatedMemory, "gpu-dedicated", "GPU DED.", "Dedicated GPU memory", Memory,
                ProcessFields.Gpu, ProcessCellFormat.Bytes, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
            },
            new(ProcessColumn.GpuSharedMemory, "gpu-shared", "GPU SHR.", "Shared GPU memory", Memory,
                ProcessFields.Gpu, ProcessCellFormat.Bytes, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
            },

            // I/O.
            new(ProcessColumn.IoRead, "io-read", "READ B/S", "I/O read bytes/s", Io, ProcessFields.IoBytes,
                ProcessCellFormat.ByteRate, Sum, 84) { Note = "Bytes read per second" + ioNote },
            new(ProcessColumn.IoWrite, "io-write", "WRITE B/S", "I/O write bytes/s", Io, ProcessFields.IoBytes,
                ProcessCellFormat.ByteRate, Sum, 84) { Note = "Bytes written per second" + ioNote },
            new(ProcessColumn.IoOther, "io-other", "OTHER B/S", "I/O other bytes/s", Io, ProcessFields.IoOther,
                ProcessCellFormat.ByteRate, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Bytes per second of I/O that is neither read nor write (device control).",
            },
            new(ProcessColumn.IoReadOperations, "io-read-ops", "READS/S", "I/O reads/s", Io,
                ProcessFields.IoOperations, ProcessCellFormat.PerSecond, Sum, 76)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Read operations per second.",
            },
            new(ProcessColumn.IoWriteOperations, "io-write-ops", "WRITES/S", "I/O writes/s", Io,
                ProcessFields.IoOperations, ProcessCellFormat.PerSecond, Sum, 76)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Write operations per second.",
            },
            new(ProcessColumn.IoOtherOperations, "io-other-ops", "OTHER/S", "I/O other/s", Io,
                ProcessFields.IoOperations, ProcessCellFormat.PerSecond, Sum, 76)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Other I/O operations per second (device control).",
            },
            new(ProcessColumn.IoReadsTotal, "io-reads-total", "READS", "I/O reads", Io, ProcessFields.IoOperations,
                ProcessCellFormat.Count, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Read operations since the process started.",
            },
            new(ProcessColumn.IoWritesTotal, "io-writes-total", "WRITES", "I/O writes", Io, ProcessFields.IoOperations,
                ProcessCellFormat.Count, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Write operations since the process started.",
            },
            new(ProcessColumn.IoOthersTotal, "io-others-total", "OTHER", "I/O other", Io, ProcessFields.IoOperations,
                ProcessCellFormat.Count, Sum, 84)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Other I/O operations since the process started.",
            },
            new(ProcessColumn.IoReadBytesTotal, "io-read-bytes-total", "READ BYTES", "I/O read bytes", Io,
                ProcessFields.IoBytes, ProcessCellFormat.Bytes, Sum, 88)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Bytes read since the process started" + ioNote,
            },
            new(ProcessColumn.IoWriteBytesTotal, "io-write-bytes-total", "WRITE BYTES", "I/O write bytes", Io,
                ProcessFields.IoBytes, ProcessCellFormat.Bytes, Sum, 88)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Bytes written since the process started" + ioNote,
            },
            new(ProcessColumn.IoOtherBytesTotal, "io-other-bytes-total", "OTHER BYTES", "I/O other bytes", Io,
                ProcessFields.IoOther, ProcessCellFormat.Bytes, Sum, 88)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Bytes of other I/O since the process started.",
            },

            // Identity.
            new(ProcessColumn.Pid, "pid", "PID", "PID", Identity, ProcessFields.None, ProcessCellFormat.Id,
                ProcessColumnAggregate.Main, 56) { Tone = ProcessCellTone.Muted },
            new(ProcessColumn.Status, "status", "STATUS", "Status", Identity, ProcessFields.Status,
                ProcessCellFormat.Status, Shared, 80) { NeedsExtended = true, Tone = ProcessCellTone.Secondary },
            new(ProcessColumn.User, "user", "USER", "User name", Identity, ProcessFields.None, ProcessCellFormat.Text,
                Shared, 104) { Tone = ProcessCellTone.Secondary },
            new(ProcessColumn.StartTime, "start-time", "STARTED", "Start time", Identity, ProcessFields.StartTime,
                ProcessCellFormat.Moment, ProcessColumnAggregate.Main, 132)
            {
                Tone = ProcessCellTone.Secondary,
                Note = "When the process started, in local time. An application shows its oldest process.",
            },
            new(ProcessColumn.Parent, "parent", "PARENT", "Parent process", Identity, ProcessFields.ParentProcessId,
                ProcessCellFormat.Text, ProcessColumnAggregate.Main, 150)
            {
                Tone = ProcessCellTone.Secondary,
                Note = "The process that started it (name · pid). \"Exited\" when that process has ended. On Linux and " +
                    "macOS, processes whose parent ended are adopted by init or launchd. An application shows the " +
                    "parent of its oldest process.",
            },
            new(ProcessColumn.SessionUser, "session-user", "SESSION USER", "Session user", Identity,
                ProcessFields.None, ProcessCellFormat.Text, Shared, 110)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Who started it: the user logged on to its session, also when it runs as another account " +
                    "(sudo, su, \"Run as administrator\"). Empty for services and boot-time daemons. Windows and Linux.",
            },
            new(ProcessColumn.Service, "service", "SERVICE", "Service", Identity, ProcessFields.None,
                ProcessCellFormat.Text, Shared, 160)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Windows: the running services the process hosts. Linux: its systemd unit (service, or the " +
                    "scope of a login session or app).",
            },
            new(ProcessColumn.SessionId, "session", "SESSION", "Session ID", Identity, ProcessFields.SessionId,
                ProcessCellFormat.Id, Shared, 64) { NeedsExtended = true, Tone = ProcessCellTone.Muted },
            new(ProcessColumn.Path, "path", "PATH", "Image path name", Identity, ProcessFields.None,
                ProcessCellFormat.Text, Shared, Flex)
            {
                MinWidth = 200, FlexWeight = 1.3, Tone = ProcessCellTone.Muted,
            },
            new(ProcessColumn.CommandLine, "command-line", "COMMAND LINE", "Command line", Identity,
                ProcessFields.None, ProcessCellFormat.Text, Shared, Flex)
            {
                MinWidth = 240, FlexWeight = 1.8, Tone = ProcessCellTone.Muted,
                Note = "Readable for your own processes; other users' need administrator rights.",
            },
            new(ProcessColumn.Description, "description", "DESCRIPTION", "Description", Identity, ProcessFields.None,
                ProcessCellFormat.Text, Shared, 180)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "File description of the executable (Windows).",
            },
            new(ProcessColumn.Platform, "platform", "PLATFORM", "Platform", Identity, ProcessFields.None,
                ProcessCellFormat.Platform, Shared, 72)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, Note = "Instruction set of the process.",
            },
            new(ProcessColumn.Elevated, "elevated", "ELEVATED", "Elevated", Identity, ProcessFields.None,
                ProcessCellFormat.YesNo, Shared, 72)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Runs with administrator (root) rights.",
            },

            // Advanced.
            new(ProcessColumn.BasePriority, "base-priority", "PRIORITY", "Base priority", Advanced,
                ProcessFields.BasePriority, ProcessCellFormat.Id, Shared, 72)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary,
                Note = "Scheduling base priority (Windows 0–31, Unix nice −20…19).",
            },
            new(ProcessColumn.Handles, "handles", "HANDLES", "Handles", Advanced, ProcessFields.HandleCount,
                ProcessCellFormat.Count, Sum, 72) { Tone = ProcessCellTone.Secondary, Note = "Open handles or file descriptors." },
            new(ProcessColumn.Threads, "threads", "THREADS", "Threads", Advanced, ProcessFields.ThreadCount,
                ProcessCellFormat.Count, Sum, 68) { Tone = ProcessCellTone.Secondary },
            new(ProcessColumn.UserObjects, "user-objects", "USER OBJ", "User objects", Advanced,
                ProcessFields.GuiObjects, ProcessCellFormat.Count, Sum, 72)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, IsExpensive = true,
                Note = "USER objects (Windows). Read only while shown: one extra system call per process.",
            },
            new(ProcessColumn.GdiObjects, "gdi-objects", "GDI OBJ", "GDI objects", Advanced, ProcessFields.GuiObjects,
                ProcessCellFormat.Count, Sum, 72)
            {
                NeedsExtended = true, Tone = ProcessCellTone.Secondary, IsExpensive = true,
                Note = "GDI objects (Windows). Read only while shown: one extra system call per process.",
            },
        ];

        return specs;
    }

    private static ulong Mask(Func<ProcessColumnSpec, bool> predicate)
    {
        var mask = 0UL;
        foreach (var spec in Specs)
        {
            if (predicate(spec))
            {
                mask |= Bit(spec.Column);
            }
        }

        return mask;
    }

    private static ProcessColumnSpec[] IndexByColumn(ProcessColumnSpec[] specs)
    {
        var byColumn = new ProcessColumnSpec[Enum.GetValues<ProcessColumn>().Length];
        foreach (var spec in specs)
        {
            byColumn[(int)spec.Column] = spec;
        }

        // Every column has exactly one spec; a missing one is a programming error found by the first test run.
        if (Array.IndexOf(byColumn, null) is var missing and >= 0)
        {
            throw new InvalidOperationException($"Process column {(ProcessColumn)missing} has no spec.");
        }

        return byColumn;
    }
}
