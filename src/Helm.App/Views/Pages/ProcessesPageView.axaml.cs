using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Helm.App.ViewModels.Pages;

namespace Helm.App.Views.Pages;

public sealed partial class ProcessesPageView : UserControl
{
    public ProcessesPageView()
    {
        InitializeComponent();
    }

    private async void OnCopyCommandLine(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProcessesPageViewModel { Details.HasCommandLine: true } page ||
            TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(page.Details.CommandLineText);
        }
        catch (InvalidOperationException)
        {
            // The clipboard is busy (another application holds it); the text stays selectable for Ctrl+C.
        }
    }
}
