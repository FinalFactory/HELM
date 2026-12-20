using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Helm.App.Views.Pages;

public sealed partial class HistoryPageView : UserControl
{
    public HistoryPageView()
    {
        InitializeComponent();

        // Clicks on the graphs (which take no focus) focus the page, so Esc reaches its key binding. Text boxes keep
        // their own focus.
        AddHandler(PointerPressedEvent, OnPointerPressedTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not TextBox && !IsKeyboardFocusWithin)
        {
            Focus();
        }
    }
}
