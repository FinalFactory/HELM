using Avalonia;
using Avalonia.Controls;

namespace Helm.App.Views;

public sealed partial class VitalTile : UserControl
{
    /// <summary>
    /// Below this card height the sub-line is dropped, so the graph keeps room for a readable plot: at the window's
    /// minimum size (960 × 600) a card is about 133 px high and its graph would otherwise get less than 45 px.
    /// </summary>
    internal const double SubLineMinimumHeight = 150;

    public VitalTile()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            // Depends on the card's height only, which the sub-line does not change (the graph takes the rest).
            SubText.IsVisible = Bounds.Height >= SubLineMinimumHeight;
        }
    }
}
