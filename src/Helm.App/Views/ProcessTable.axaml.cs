using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Helm.App.ViewModels;
using Helm.App.Views.Processes;

namespace Helm.App.Views;

public sealed partial class ProcessTable : UserControl
{
    /// <summary>Shows the built-in title, count and filter bar (the Overview); pages with their own toolbar hide it.</summary>
    public static readonly StyledProperty<bool> ShowToolbarProperty =
        AvaloniaProperty.Register<ProcessTable, bool>(nameof(ShowToolbar), true);

    /// <summary>Left and right padding of the header and of every row (Theme: ListBox.table ListBoxItem).</summary>
    private const double RowPadding = 28;

    public ProcessTable()
    {
        InitializeComponent();
        RowList.PropertyChanged += OnRowListPropertyChanged;
        RowList.AddHandler(ScrollViewer.ScrollChangedEvent, OnRowsScrolled);

        // Tunnelling: the list's scroll viewer would take Left and Right to scroll sideways first.
        RowList.AddHandler(KeyDownEvent, OnRowListKeyDown, RoutingStrategies.Tunnel);
    }

    public bool ShowToolbar
    {
        get => GetValue(ShowToolbarProperty);
        set => SetValue(ShowToolbarProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowToolbarProperty)
        {
            Toolbar.IsVisible = change.GetNewValue<bool>();
        }
    }

    /// <summary>
    /// The columns fill the list's width (header and rows alike, through the inherited available width); wider
    /// layouts scroll sideways.
    /// </summary>
    private void OnRowListPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            var width = Math.Max(0, RowList.Bounds.Width - RowPadding);
            if (!ProcessColumnsPanel.GetAvailableWidth(this).Equals(width))
            {
                ProcessColumnsPanel.SetAvailableWidth(this, width);
            }
        }
    }

    /// <summary>The header follows the rows' sideways scrolling.</summary>
    private void OnRowsScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is ScrollViewer rows && !ReferenceEquals(rows, HeaderScroll) &&
            !HeaderScroll.Offset.X.Equals(rows.Offset.X))
        {
            HeaderScroll.Offset = new Vector(rows.Offset.X, 0);
        }
    }

    /// <summary>
    /// Right expands the selected row, Left collapses it (tree and expandable groups); otherwise the keys scroll a
    /// wide list sideways as usual.
    /// </summary>
    private void OnRowListKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ProcessTableViewModel table || table.SelectedRow is not { IsExpandable: true } row)
        {
            return;
        }

        if ((e.Key == Key.Right && !row.IsExpanded) || (e.Key == Key.Left && row.IsExpanded))
        {
            table.ToggleExpand(row);
            e.Handled = true;
        }
    }
}
