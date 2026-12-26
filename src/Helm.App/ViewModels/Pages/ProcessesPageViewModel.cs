using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using Helm.App.Formatting;
using Helm.App.ViewModels.Network;
using Helm.App.ViewModels.Processes;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Pages;

/// <summary>
/// The Processes page (spec section 7): every process with selectable columns, sorting, filter, grouping by
/// application or a tree by parent, and a details drawer with every column's value, the application's history and
/// actions (end, set priority, block in the firewall) behind a confirmation. Asks the session for the fast process
/// interval only while visible; updates arriving while hidden are applied when the page shows again.
/// </summary>
public sealed partial class ProcessesPageViewModel : PageViewModel
{
    private readonly IHelmSession _session;
    private readonly UiCoalescer _processes;
    private readonly UiCoalescer _settings;
    private readonly Action<Action> _post;
    private FirewallInfo? _firewall;
    private bool _firewallAsked;
    private DisplaySettings _display;
    private bool _active;
    private bool _dirty = true;
    private bool _applyingSettings;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the Avalonia dispatcher.</param>
    public ProcessesPageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("processes", "Processes")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _post = post ?? (static action => Dispatcher.UIThread.Post(action));
        _display = session.Settings.Display;

        Table = new ProcessTableViewModel
        {
            AllowExpand = true,
            ShowMilestones = true,
            Layout = ProcessColumnLayout.FromKeys(_display.ProcessColumns),
            Mode = _display.GroupProcesses ? ProcessListMode.Grouped : ProcessListMode.Flat,
            Formatter = ValueFormatter.From(_display),
            // The details drawer shows the memory trend even when the column is hidden.
            TrackMemoryTrend = true,
            NetworkUnavailableText = ProcessColumns.TrafficUnavailableText(session.PlatformName),
        };
        ColumnOptions = ProcessColumns.All
            .Where(static c => c != ProcessColumn.Name)
            .Select(c => new ProcessColumnOption(c, Table.Layout.Contains(c), SetColumnVisible))
            .ToArray();
        ColumnSections = ProcessColumns.Sections
            .Select(section => new ProcessColumnSectionViewModel(ProcessColumns.SectionTitle(section),
                ColumnOptions.Where(o => ProcessColumns.Spec(o.Column).Section == section).ToArray()))
            .Where(static section => section.Options.Count > 0)
            .ToArray();
        Table.SelectionChanged += OnSelectionChanged;
        Table.PropertyChanged += OnTablePropertyChanged;

        _processes = new UiCoalescer(OnProcessesUpdated, post);
        _settings = new UiCoalescer(ApplySettings, post);
        session.ProcessesUpdated += _processes.Request;
        session.SettingsChanged += _settings.Request;
        Refresh();
    }

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    public ProcessTableViewModel Table { get; }

    public ProcessDetailsViewModel Details { get; } = new();

    /// <summary>Columns the user can show or hide (all but the name).</summary>
    public IReadOnlyList<ProcessColumnOption> ColumnOptions { get; }

    /// <summary><see cref="ColumnOptions"/> grouped as the chooser shows them (Usage, Memory, I/O, Identity, Advanced).</summary>
    public IReadOnlyList<ProcessColumnSectionViewModel> ColumnSections { get; }

    /// <summary>The platform offers process actions; otherwise they are hidden.</summary>
    public bool CanControl => _session.ProcessControl is not null;

    [ObservableProperty]
    public partial bool IsDetailsOpen { get; private set; }

    /// <summary>Actions are offered for the shown process (the platform has them and the process still runs).</summary>
    [ObservableProperty]
    public partial bool CanAct { get; private set; }

    /// <summary>
    /// The shown process's program can be blocked in the OS firewall: HELM can change the firewall here, the
    /// executable is known and the process still runs.
    /// </summary>
    [ObservableProperty]
    public partial bool CanBlockInFirewall { get; private set; }

    /// <summary>A firewall change is running (it may wait for an elevation prompt).</summary>
    [ObservableProperty]
    public partial bool IsBlocking { get; private set; }

    /// <summary>The last firewall change, for tests: completes when its result is shown.</summary>
    internal Task? FirewallTask { get; private set; }

    /// <summary>An action waiting for confirmation, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming), nameof(ConfirmText), nameof(ConfirmButtonText))]
    public partial ProcessAction? PendingAction { get; private set; }

    public bool IsConfirming => PendingAction is not null;

    public string ConfirmText => PendingAction switch
    {
        { Kind: ProcessActionKind.End } a => "End " + Describe(a) + "? Unsaved work in it is lost.",
        { Kind: ProcessActionKind.BlockInFirewall } a => "Block " + DirectionText(a.Direction) + " connections of " +
            a.Program + " in " + (_firewall?.Name ?? "the firewall") +
            "? Every process of this program is affected; remove the rule on the Network page.",
        { } a => "Set the priority of " + Describe(a) + " to " + PriorityName(a.Priority) + "?",
        _ => "",
    };

    public string ConfirmButtonText => PendingAction?.Kind switch
    {
        ProcessActionKind.End => "End process",
        ProcessActionKind.BlockInFirewall => "Block",
        _ => "Set priority",
    };

    /// <summary>The result of the last action (success or the platform's failure message).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionMessage))]
    public partial string ActionMessage { get; private set; } = "";

    public bool HasActionMessage => ActionMessage.Length > 0;

    [ObservableProperty]
    public partial bool ActionFailed { get; private set; }

    /// <summary>How many times the list was rebuilt from a process sample; tests use it to prove coalescing.</summary>
    public int UpdateCount { get; private set; }

    public override void SetActive(bool active)
    {
        _active = active;
        _session.ProcessesVisible = active;
        if (active && _dirty)
        {
            Refresh();
        }
    }

    /// <summary>
    /// Selects a process and reveals it (clears a hiding filter, expands its group) and opens its details. Used by
    /// the command palette. Returns false when the process is not in the latest list.
    /// </summary>
    public bool ShowProcess(int processId)
    {
        if (_dirty)
        {
            Refresh();
        }

        if (!Table.Select(processId))
        {
            return false;
        }

        ShowSelected();
        return true;
    }

    [RelayCommand]
    private void CloseDetails()
    {
        Table.SelectedRow = null;
        Details.Clear();
        IsDetailsOpen = false;
        CanAct = false;
        CanBlockInFirewall = false;
        PendingAction = null;
        ActionMessage = "";
    }

    [RelayCommand]
    private void RequestEnd()
    {
        if (Target() is { } process)
        {
            ActionMessage = "";
            PendingAction = new ProcessAction(ProcessActionKind.End, process.ProcessId, process.StartTimeTicks,
                Details.Name);
        }
    }

    [RelayCommand]
    private void RequestPriority(ProcessPriority priority)
    {
        if (Target() is { } process)
        {
            ActionMessage = "";
            PendingAction = new ProcessAction(ProcessActionKind.SetPriority, process.ProcessId,
                process.StartTimeTicks, Details.Name, priority);
        }
    }

    /// <summary>Asks to block the shown process's program in the firewall (inbound or outbound).</summary>
    [RelayCommand]
    private void RequestBlock(FirewallDirection direction)
    {
        if (CanBlockInFirewall && Details.Process is { ExecutablePath: { Length: > 0 } program } process)
        {
            ActionMessage = "";
            PendingAction = new ProcessAction(ProcessActionKind.BlockInFirewall, process.ProcessId,
                process.StartTimeTicks, Details.Name, Program: program, Direction: direction);
        }
    }

    /// <summary>Back to the default columns (name, PID, CPU, memory).</summary>
    [RelayCommand]
    private void ResetColumns()
    {
        var layout = new ProcessColumnLayout(ProcessColumns.Defaults);
        if (layout.Columns.SequenceEqual(Table.Layout.Columns))
        {
            return;
        }

        Table.Layout = layout;
        foreach (var option in ColumnOptions)
        {
            option.Sync(layout.Contains(option.Column));
        }

        var keys = layout.Keys.ToList();
        SaveDisplay(display => display.ProcessColumns = keys);
    }

    [RelayCommand]
    private void CancelAction() => PendingAction = null;

    [RelayCommand]
    private void ConfirmAction()
    {
        if (PendingAction is { Kind: ProcessActionKind.BlockInFirewall } block)
        {
            PendingAction = null;
            FirewallTask = Block(block);
            return;
        }

        if (PendingAction is not { } action || _session.ProcessControl is not { } control)
        {
            PendingAction = null;
            return;
        }

        PendingAction = null;
        string? failure;
        var succeeded = action.Kind == ProcessActionKind.End
            ? control.TryTerminate(action.ProcessId, action.StartTimeTicks, out failure)
            : control.TrySetPriority(action.ProcessId, action.StartTimeTicks, action.Priority, out failure);

        ActionFailed = !succeeded;
        ActionMessage = succeeded
            ? action.Kind == ProcessActionKind.End
                ? "Ended " + Describe(action) + "."
                : "Priority of " + Describe(action) + " set to " + PriorityName(action.Priority) + "."
            : string.IsNullOrWhiteSpace(failure)
                ? (action.Kind == ProcessActionKind.End ? "Could not end " : "Could not change the priority of ") +
                    Describe(action) + "."
                : failure;
    }

    /// <summary>Display name of a priority ("Below normal").</summary>
    public static string PriorityName(ProcessPriority priority) => priority switch
    {
        ProcessPriority.Idle => "Idle",
        ProcessPriority.BelowNormal => "Below normal",
        ProcessPriority.Normal => "Normal",
        ProcessPriority.AboveNormal => "Above normal",
        ProcessPriority.High => "High",
        _ => priority.ToString(),
    };

    private static string DirectionText(FirewallDirection direction) =>
        direction == FirewallDirection.Inbound ? "incoming" : "outgoing";

    /// <summary>Adds the firewall rule off the UI thread (it may wait for an elevation prompt) and shows the result.</summary>
    private async Task Block(ProcessAction action)
    {
        IsBlocking = true;
        ActionMessage = "";
        var (ok, failure) = await FirewallActions.BlockProgramAsync(_session, action.Program!, action.Direction)
            .ConfigureAwait(false);
        var done = new TaskCompletionSource();
        _post(() =>
        {
            IsBlocking = false;
            ActionFailed = !ok;
            ActionMessage = ok
                ? "Blocked " + DirectionText(action.Direction) + " connections of " + action.Name +
                    ". Remove the rule on the Network page."
                : failure ?? "The firewall did not add the rule.";
            done.SetResult();
        });
        await done.Task.ConfigureAwait(false);
    }

    /// <summary>Asks the session about the firewall once, off the UI thread (it may ask the OS).</summary>
    private void QueryFirewall()
    {
        if (_firewallAsked)
        {
            return;
        }

        _firewallAsked = true;
        _ = Task.Run(() =>
        {
            FirewallInfo? info;
            try
            {
                info = _session.GetFirewall();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                or TimeoutException or ObjectDisposedException)
            {
                // No firewall access (or the collector went away): the action stays hidden.
                info = null;
            }

            _post(() =>
            {
                _firewall = info;
                UpdateCanBlock();
            });
        });
    }

    private void UpdateCanBlock() =>
        CanBlockInFirewall = _firewall is { CanModify: true } && IsDetailsOpen && !Details.HasExited &&
            !string.IsNullOrEmpty(Details.Process?.ExecutablePath);

    private static string Describe(ProcessAction action) =>
        action.Name + " (" + action.ProcessId.ToString(CultureInfo.InvariantCulture) + ")";

    private ProcessInfo? Target() => CanAct ? Details.Process : null;

    private void OnProcessesUpdated()
    {
        if (!_active)
        {
            // Applied when the page shows again; a hidden page does no work.
            _dirty = true;
            return;
        }

        Refresh();
    }

    private void Refresh()
    {
        _dirty = false;
        UpdateCount++;
        Table.PackagePowerWatts = PackagePower();
        Table.Update(_session.Processes);
        if (IsDetailsOpen)
        {
            ShowSelected();
        }
    }

    private void OnSelectionChanged()
    {
        if (Table.SelectedRow is not null)
        {
            if (Details.Process is { } shown && Table.SelectedRow.Process.ProcessId != shown.ProcessId)
            {
                // Another process: a pending confirmation or an old result does not apply to it.
                PendingAction = null;
                ActionMessage = "";
            }

            ShowSelected();
            return;
        }

        // The selected process ended: keep its last facts in the drawer, marked as ended.
        if (IsDetailsOpen && Details.Process is { } process && !Contains(_session.Processes, process))
        {
            Details.MarkExited();
            CanAct = false;
            PendingAction = null;
            UpdateCanBlock();
            return;
        }

        CloseDetails();
    }

    private void ShowSelected()
    {
        if (Table.SelectedRow is not { } row)
        {
            if (Details.Process is { } process && !Contains(Table.Snapshot, process))
            {
                Details.MarkExited();
                CanAct = false;
                UpdateCanBlock();
            }

            return;
        }

        Details.Show(row.Process, Table.Snapshot, Table.Formatter, _session.ProcessHistory, _session.History.Tiers,
            Table.PackagePowerWatts, Table.MemoryTrendOf(row.Process), Table.NetworkUnavailableText);
        IsDetailsOpen = true;
        CanAct = CanControl;
        QueryFirewall();
        UpdateCanBlock();
    }

    /// <summary>CPU package power now, for the power estimate; NaN when the machine has no such sensor.</summary>
    private double PackagePower() =>
        _session.Latest.Get(SensorRole.CpuPackagePower).TryGet(out var watts) ? watts : double.NaN;

    private static bool Contains(ProcessSnapshot snapshot, ProcessInfo process)
    {
        foreach (var other in snapshot.Processes)
        {
            if (other.ProcessId == process.ProcessId && other.StartTimeTicks == process.StartTimeTicks)
            {
                return true;
            }
        }

        return false;
    }

    private void OnTablePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Grouped and flat are remembered (DisplaySettings.GroupProcesses); the tree is a view of the moment.
        if (e.PropertyName == nameof(ProcessTableViewModel.Mode) && !_applyingSettings &&
            Table.Mode != ProcessListMode.Tree && (Table.Mode == ProcessListMode.Grouped) != _display.GroupProcesses)
        {
            var grouped = Table.Mode == ProcessListMode.Grouped;
            SaveDisplay(display => display.GroupProcesses = grouped);
        }
    }

    private void SetColumnVisible(ProcessColumn column, bool visible)
    {
        var layout = Table.Layout.With(column, visible);
        if (ReferenceEquals(layout, Table.Layout))
        {
            return;
        }

        Table.Layout = layout;
        var keys = layout.Keys.ToList();
        SaveDisplay(display => display.ProcessColumns = keys);
    }

    private void SaveDisplay(Action<DisplaySettings> change)
    {
        var settings = _session.Settings;
        change(settings.Display);
        _display = settings.Display;
        _session.ApplySettings(settings);
    }

    private void ApplySettings()
    {
        _applyingSettings = true;
        try
        {
            _display = _session.Settings.Display;
            var layout = ProcessColumnLayout.FromKeys(_display.ProcessColumns);
            if (!layout.Columns.SequenceEqual(Table.Layout.Columns))
            {
                Table.Layout = layout;
            }

            foreach (var option in ColumnOptions)
            {
                option.Sync(Table.Layout.Contains(option.Column));
            }

            if (Table.Mode != ProcessListMode.Tree)
            {
                Table.Mode = _display.GroupProcesses ? ProcessListMode.Grouped : ProcessListMode.Flat;
            }

            if (Table.Formatter.NetworkUnit != _display.NetworkUnit ||
                Table.Formatter.TemperatureUnit != _display.TemperatureUnit)
            {
                Table.Formatter = ValueFormatter.From(_display);
            }
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.ProcessesUpdated -= _processes.Request;
            _session.SettingsChanged -= _settings.Request;
            Table.SelectionChanged -= OnSelectionChanged;
            Table.PropertyChanged -= OnTablePropertyChanged;
        }

        base.Dispose(disposing);
    }
}
