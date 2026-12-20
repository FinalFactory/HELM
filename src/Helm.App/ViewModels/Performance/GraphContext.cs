using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Graphs;
using Helm.Core.History;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Performance;

/// <summary>
/// The time state every graph on one page shares (spec section 5): the history, one time axis with the log/linear
/// toggle, the moment at the right edge and one hover cursor. Graph view models hold a reference to it, so a page
/// moves all its graphs by setting <see cref="Now"/> once per sample.
/// </summary>
public sealed partial class GraphContext : ObservableObject
{
    private DisplaySettings _display;

    public GraphContext(IHistoryReader history, DisplaySettings display)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(display);
        History = history;
        _display = display;
        IsLogarithmic = display.LogarithmicTimeByDefault;
        Axis = CreateAxis();
    }

    public IHistoryReader History { get; }

    /// <summary>The cursor shared by all graphs of the page.</summary>
    public GraphCursor Cursor { get; } = new();

    /// <summary>Time of the latest sample; graphs reload when it changes.</summary>
    [ObservableProperty]
    public partial DateTimeOffset Now { get; set; }

    [ObservableProperty]
    public partial bool IsLogarithmic { get; set; }

    [ObservableProperty]
    public partial TimeAxis Axis { get; private set; }

    /// <summary>Takes over a new knee and span from the settings; the log/linear choice stays.</summary>
    public void ApplyDisplay(DisplaySettings display)
    {
        ArgumentNullException.ThrowIfNull(display);
        _display = display;
        Axis = CreateAxis();
    }

    [RelayCommand]
    private void SetLogarithmic() => IsLogarithmic = true;

    [RelayCommand]
    private void SetLinear() => IsLogarithmic = false;

    partial void OnIsLogarithmicChanged(bool value) => Axis = CreateAxis();

    private TimeAxis CreateAxis() => TimeAxis.FromSettings(_display, IsLogarithmic);
}
