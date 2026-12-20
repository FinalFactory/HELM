using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Helm.App.ViewModels;

namespace Helm.App.Views;

public sealed partial class MainWindow : Window
{
    // On Windows, Avalonia draws minimize, maximize and close (3 × 45 px, 2 px apart, inside a 1 px frame) over the
    // right end of an extended title bar; macOS draws its traffic lights over the left end.
    private const double WindowsCaptionButtonsWidth = 140;
    private const double MacTrafficLightsWidth = 72;

    /// <summary>The palette list is wider than the search box, so result details fit; it is centred under the box.</summary>
    private const double PaletteWidth = 560;

    /// <summary>
    /// Rail height (padding included) that the 14 entries, three group titles and Settings need at the normal
    /// density (32 px entries, 18 px between groups: about 610 px); below it the rail turns tight (28 px entries,
    /// 10 px between groups, about 530 px), which fits the window's minimum height of 600.
    /// </summary>
    private const double RailTightBelow = 616;

    private MainViewModel? _viewModel;

    /// <summary>For the XAML previewer.</summary>
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel);
        FindBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        FindBox.GotFocus += OnSearchGotFocus;
        FindBox.LostFocus += OnSearchLostFocus;
        FindField.PropertyChanged += OnSearchFieldPropertyChanged;
        Rail.PropertyChanged += OnRailPropertyChanged;
    }

    public MainWindow(MainViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    /// <summary>Focuses the title-bar search and opens the palette (Ctrl+K).</summary>
    public void FocusSearch()
    {
        FindBox.Focus(NavigationMethod.Tab);
        FindBox.SelectAll();
        _viewModel?.Palette.Open();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplyAccent(_viewModel.Accent);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsExtendedIntoWindowDecorationsProperty)
        {
            UpdateCaptionSpace();
        }
        else if (change.Property == WindowStateProperty && DataContext is MainViewModel viewModel)
        {
            viewModel.SetWindowVisible(change.GetNewValue<WindowState>() != WindowState.Minimized);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateCaptionSpace();
        PlacePalette();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Accent) && _viewModel is not null)
        {
            ApplyAccent(_viewModel.Accent);
        }
    }

    /// <summary>
    /// The accent brush is one shared resource that every view uses through StaticResource; changing its colour
    /// recolours selection, focus and the "now" marker everywhere at the next frame.
    /// </summary>
    private void ApplyAccent(Color accent)
    {
        if (this.TryFindResource("Helm.Brush.Accent", out var resource) && resource is SolidColorBrush brush &&
            brush.Color != accent)
        {
            brush.Color = accent;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var command = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (command && e.Key == Key.K)
        {
            FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel is { Alerts.IsListOpen: true })
        {
            _viewModel.Alerts.CloseList();
            e.Handled = true;
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null || !_viewModel.Palette.HandleKey(e.Key))
        {
            return;
        }

        e.Handled = true;
        if (e.Key is Key.Enter or Key.Escape)
        {
            // Done with the search: give the keyboard back to the page.
            FocusManager?.Focus(null);
        }
    }

    private void OnSearchGotFocus(object? sender, FocusChangedEventArgs e) => _viewModel?.Palette.Open();

    /// <summary>
    /// The keyboard left the search (Tab, or a click on a focusable control elsewhere): the palette closes. Focus that
    /// moves into the palette list keeps it open; focus that goes nowhere is left to the pointer handler, so a click on
    /// a result still runs it.
    /// </summary>
    private void OnSearchLostFocus(object? sender, FocusChangedEventArgs e)
    {
        if (_viewModel is { Palette.IsOpen: true } && e.NewFocusedElement is Visual next && !IsWithin(next, FindField) &&
            !IsWithin(next, PaletteHost))
        {
            _viewModel.Palette.Close();
        }
    }

    /// <summary>A click outside the search box and its list closes the palette; outside the alert list closes it.</summary>
    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null || e.Source is not Visual source)
        {
            return;
        }

        if (_viewModel.Palette.IsOpen && !IsWithin(source, FindField) && !IsWithin(source, PaletteHost))
        {
            _viewModel.Palette.Close();
            if (FindBox.IsFocused)
            {
                FocusManager?.Focus(null);
            }
        }

        if (_viewModel.Alerts.IsListOpen && !IsWithin(source, AlertsFlyoutHost) && !IsWithin(source, AlertsIndicator))
        {
            _viewModel.Alerts.CloseList();
        }
    }

    private static bool IsWithin(Visual source, Visual container) =>
        ReferenceEquals(source, container) || source.GetVisualAncestors().Contains(container);

    private void OnSearchFieldPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            PlacePalette();
        }
    }

    /// <summary>The rail's density follows its height only, which the tight class does not change: no layout loop.</summary>
    private void OnRailPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            Rail.Classes.Set("tight", Rail.Bounds.Height < RailTightBelow);
        }
    }

    /// <summary>Centres the palette list under the search box, kept inside the window.</summary>
    private void PlacePalette()
    {
        if (FindField.TranslatePoint(new Point(0, FindField.Bounds.Height), RootPanel) is not { } bottomLeft)
        {
            return;
        }

        var width = Math.Min(Math.Max(PaletteWidth, FindField.Bounds.Width), Math.Max(0, RootPanel.Bounds.Width - 16));
        var left = bottomLeft.X + ((FindField.Bounds.Width - width) / 2);
        left = Math.Clamp(left, 8, Math.Max(8, RootPanel.Bounds.Width - width - 8));
        var top = bottomLeft.Y + 4;
        PaletteHost.Width = width;
        PaletteHost.Margin = new Thickness(left, top, 0, 0);
        // Never past the status bar: the list scrolls instead.
        PaletteHost.MaxHeight = Math.Max(120, RootPanel.Bounds.Height - top - 40);
    }

    private void UpdateCaptionSpace()
    {
        // The platform reports the extended client area while the XAML is still being loaded, before the named
        // parts exist; OnOpened applies the space then.
        if (CaptionSpacer is null || TitleBarGrid is null)
        {
            return;
        }

        var extended = IsExtendedIntoWindowDecorations;
        CaptionSpacer.Width = extended && OperatingSystem.IsWindows() ? WindowsCaptionButtonsWidth - 8 : 0;
        TitleBarGrid.Margin = new Thickness(extended && OperatingSystem.IsMacOS() ? MacTrafficLightsWidth : 16, 0,
            extended && OperatingSystem.IsWindows() ? 0 : 16, 0);
    }
}
