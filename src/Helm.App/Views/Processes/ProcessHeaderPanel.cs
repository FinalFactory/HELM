using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Helm.App.ViewModels;

namespace Helm.App.Views.Processes;

/// <summary>
/// The header of the process list: one sort button per visible column ("CpuHeader", "ThreadsHeader", …), created
/// when a column is first shown and kept for when it is shown again. Clicking sorts; the sorted header is
/// highlighted with its arrow; the tooltip names the column and what it means.
/// </summary>
public sealed class ProcessHeaderPanel : ProcessColumnsPanel
{
    public static readonly StyledProperty<ProcessTableViewModel?> TableProperty =
        AvaloniaProperty.Register<ProcessHeaderPanel, ProcessTableViewModel?>(nameof(Table));

    private readonly Button?[] _buttons = new Button?[ProcessColumns.Count];
    private ProcessTableViewModel? _table;

    public ProcessTableViewModel? Table
    {
        get => GetValue(TableProperty);
        set => SetValue(TableProperty, value);
    }

    /// <summary>The header button of a column, or null when it was never shown.</summary>
    public Button? HeaderOf(ProcessColumn column) => _buttons[(int)column];

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TableProperty)
        {
            Bind(change.GetNewValue<ProcessTableViewModel?>());
        }
    }

    private void Bind(ProcessTableViewModel? table)
    {
        if (_table is not null)
        {
            _table.PropertyChanged -= OnTableChanged;
            foreach (var header in _table.Headers.All)
            {
                header.PropertyChanged -= OnHeaderChanged;
            }
        }

        Children.Clear();
        Array.Clear(_buttons);
        _table = table;
        if (table is null)
        {
            return;
        }

        table.PropertyChanged += OnTableChanged;
        foreach (var header in table.Headers.All)
        {
            header.PropertyChanged += OnHeaderChanged;
        }

        Sync();
    }

    private void OnTableChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProcessTableViewModel.Layout) or nameof(ProcessTableViewModel.ShowExpanders))
        {
            Sync();
        }
    }

    private void OnHeaderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is ProcessColumnHeader header && _buttons[(int)header.Column] is { } button)
        {
            Refresh(button, header);
        }
    }

    /// <summary>Creates the buttons of newly visible columns and follows the table's layout.</summary>
    private void Sync()
    {
        if (_table is not { } table)
        {
            return;
        }

        foreach (var column in table.Layout.Columns)
        {
            if (_buttons[(int)column] is null)
            {
                var button = Create(table, column);
                _buttons[(int)column] = button;
                Children.Add(button);
            }
        }

        if (_buttons[(int)ProcessColumn.Name] is { } name)
        {
            name.Classes.Set("indented", table.ShowExpanders);
        }

        Layout = table.Layout;
    }

    private static Button Create(ProcessTableViewModel table, ProcessColumn column)
    {
        var spec = ProcessColumns.Spec(column);
        var button = new Button
        {
            Name = column + "Header",
            Command = table.SortCommand,
            CommandParameter = column,
            HorizontalContentAlignment = spec.IsNumeric ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Content = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap },
        };
        button.Classes.Add("flat");
        button.Classes.Add("header");
        SetColumn(button, column);
        AutomationProperties.SetName(button, "Sort by " + spec.DisplayName);
        ToolTip.SetTip(button, spec.Note is null ? spec.DisplayName : spec.DisplayName + ": " + spec.Note);
        Refresh(button, table.Headers[column]);
        return button;
    }

    private static void Refresh(Button button, ProcessColumnHeader header)
    {
        ((TextBlock)button.Content!).Text = header.Text;
        button.Classes.Set("sorted", header.IsSorted);
    }
}
