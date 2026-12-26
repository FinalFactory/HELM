using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.ViewModels;
using Helm.App.Views.Processes;

namespace Helm.App.Views;

public sealed partial class ProcessTable : UserControl
{
    /// <summary>Shows the built-in title, count and filter bar (the Overview); pages with their own toolbar hide it.</summary>
    public static readonly StyledProperty<bool> ShowToolbarProperty =
        AvaloniaProperty.Register<ProcessTable, bool>(nameof(ShowToolbar), true);

    /// <summary>
    /// Optional command invoked when the user activates a row (double-click or Enter), with the
    /// <see cref="ProcessRowViewModel"/> as parameter. Used by the Overview to jump to the Processes page.
    /// </summary>
    public static readonly StyledProperty<ICommand?> RowActivatedCommandProperty =
        AvaloniaProperty.Register<ProcessTable, ICommand?>(nameof(RowActivatedCommand));

    /// <summary>Left and right padding of the header and of every row (Theme: ListBox.table ListBoxItem).</summary>
    private const double RowPadding = 28;

    /// <summary>Total horizontal space reserved by the left-side milestone gutter (64 px + 16 px margin).</summary>
    private const double MilestoneGutterWidth = 80;

    private ProcessTableViewModel? _table;

    public ProcessTable()
    {
        InitializeComponent();
        RowList.PropertyChanged += OnRowListPropertyChanged;
        RowList.AddHandler(ScrollViewer.ScrollChangedEvent, OnRowsScrolled);

        // Tunnelling: the list's scroll viewer would take Left and Right to scroll sideways first.
        RowList.AddHandler(KeyDownEvent, OnRowListKeyDown, RoutingStrategies.Tunnel);
        RowList.DoubleTapped += OnRowListDoubleTapped;
    }

    public bool ShowToolbar
    {
        get => GetValue(ShowToolbarProperty);
        set => SetValue(ShowToolbarProperty, value);
    }

    public ICommand? RowActivatedCommand
    {
        get => GetValue(RowActivatedCommandProperty);
        set => SetValue(RowActivatedCommandProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachTable(DataContext as ProcessTableViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachTable(DataContext as ProcessTableViewModel);
        UpdateAvailableWidth();
        if (_table?.SelectedRow is { } selected)
        {
            Dispatcher.UIThread.Post(() => ScrollTo(selected), DispatcherPriority.Loaded);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        AttachTable(null);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowToolbarProperty)
        {
            Toolbar.IsVisible = change.GetNewValue<bool>();
        }
    }

    private void AttachTable(ProcessTableViewModel? table)
    {
        if (ReferenceEquals(table, _table))
        {
            return;
        }

        if (_table is not null)
        {
            _table.PropertyChanged -= OnTablePropertyChanged;
            _table.ScrollRequested -= OnScrollRequested;
        }

        _table = table;
        if (table is not null)
        {
            table.PropertyChanged += OnTablePropertyChanged;
            table.ScrollRequested += OnScrollRequested;
        }

        UpdateAvailableWidth();
    }

    private void OnTablePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProcessTableViewModel.ShowMilestoneRail))
        {
            UpdateAvailableWidth();
        }
    }

    private void OnScrollRequested(ProcessRowViewModel row) => ScrollTo(row);

    private void ScrollTo(ProcessRowViewModel row)
    {
        if (VisualRoot is not null && ReferenceEquals(_table?.SelectedRow, row))
        {
            RowList.ScrollIntoView(row);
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
            UpdateAvailableWidth();
        }
    }

    private void UpdateAvailableWidth()
    {
        var gutter = _table?.ShowMilestoneRail == true ? MilestoneGutterWidth : 0;
        var width = Math.Max(0, RowList.Bounds.Width - RowPadding - gutter);
        if (!ProcessColumnsPanel.GetAvailableWidth(this).Equals(width))
        {
            ProcessColumnsPanel.SetAvailableWidth(this, width);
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
    /// Right expands the selected row, Left collapses it (tree and expandable groups); Enter activates the selected
    /// row when <see cref="RowActivatedCommand"/> is bound; otherwise the keys scroll a wide list sideways as usual.
    /// </summary>
    private void OnRowListKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ProcessTableViewModel table || table.SelectedRow is not { } row)
        {
            return;
        }

        if (e.Key == Key.Enter && TryActivate(row))
        {
            e.Handled = true;
            return;
        }

        if (!row.IsExpandable)
        {
            return;
        }

        if ((e.Key == Key.Right && !row.IsExpanded) || (e.Key == Key.Left && row.IsExpanded))
        {
            table.ToggleExpand(row);
            e.Handled = true;
        }
    }

    private void OnRowListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || source.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        var item = source.FindAncestorOfType<ListBoxItem>();
        if (item?.DataContext is ProcessRowViewModel row && TryActivate(row))
        {
            e.Handled = true;
        }
    }

    private bool TryActivate(ProcessRowViewModel row)
    {
        if (RowActivatedCommand is { } command && command.CanExecute(row))
        {
            command.Execute(row);
            return true;
        }

        return false;
    }
}
