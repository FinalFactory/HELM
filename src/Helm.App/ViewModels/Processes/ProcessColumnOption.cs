using CommunityToolkit.Mvvm.ComponentModel;
using Helm.Core.Network;

namespace Helm.App.ViewModels.Processes;

/// <summary>One entry of the column chooser: a column the user can show or hide.</summary>
public sealed partial class ProcessColumnOption : ObservableObject
{
    private readonly Action<ProcessColumn, bool> _changed;
    private bool _syncing;

    internal ProcessColumnOption(ProcessColumn column, bool visible, Action<ProcessColumn, bool> changed)
    {
        var spec = ProcessColumns.Spec(column);
        Column = column;
        Title = spec.DisplayName;
        IsExpensive = spec.IsExpensive;
        ToolTip = spec.Note ?? spec.DisplayName;
        _changed = changed;
        Sync(visible);
    }

    public ProcessColumn Column { get; }

    public string Title { get; }

    /// <summary>Reading the column costs real time (the chooser marks it "slower").</summary>
    public bool IsExpensive { get; }

    /// <summary>What the column means.</summary>
    public string ToolTip { get; }

    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    /// <summary>Follows the layout without reporting a change back.</summary>
    internal void Sync(bool visible)
    {
        _syncing = true;
        try
        {
            IsVisible = visible;
        }
        finally
        {
            _syncing = false;
        }
    }

    partial void OnIsVisibleChanged(bool value)
    {
        if (!_syncing && _changed is not null)
        {
            _changed(Column, value);
        }
    }
}

/// <summary>A group of the column chooser ("Usage", "Memory", "I/O", "Identity", "Advanced").</summary>
public sealed class ProcessColumnSectionViewModel(string title, IReadOnlyList<ProcessColumnOption> options)
{
    /// <summary>Upper-case micro label.</summary>
    public string Title { get; } = title.ToUpperInvariant();

    public IReadOnlyList<ProcessColumnOption> Options { get; } = options;
}

/// <summary>An action on a process that waits for the user's confirmation.</summary>
public enum ProcessActionKind
{
    End,
    SetPriority,

    /// <summary>Add a firewall rule that blocks the process's program.</summary>
    BlockInFirewall,
}

/// <param name="Kind">What to do.</param>
/// <param name="ProcessId">Target pid.</param>
/// <param name="StartTimeTicks">Target start time; guards against a reused pid.</param>
/// <param name="Name">Target name, for the messages.</param>
/// <param name="Priority">The new priority for <see cref="ProcessActionKind.SetPriority"/>.</param>
/// <param name="Program">The executable for <see cref="ProcessActionKind.BlockInFirewall"/>.</param>
/// <param name="Direction">The direction for <see cref="ProcessActionKind.BlockInFirewall"/>.</param>
public sealed record ProcessAction(ProcessActionKind Kind, int ProcessId, long StartTimeTicks, string Name,
    Core.Processes.ProcessPriority Priority = Core.Processes.ProcessPriority.Normal, string? Program = null,
    FirewallDirection Direction = FirewallDirection.Outbound);
