using Avalonia;
using Avalonia.Controls;

namespace Helm.App.Views;

/// <summary>
/// Shows its child only when the child fits at its natural width; otherwise it takes no width and draws nothing.
/// For secondary header content (a legend, a "/ 64.0 GiB" suffix, the "TIME AXIS" caption) that must give way
/// before a card's value or label is trimmed. Place it where its width is constrained (a star column, the fill of a
/// dock panel): in an auto column it always fits.
/// </summary>
public sealed class FitOrHide : Decorator
{
    public FitOrHide()
    {
        // A child that does not fit is arranged outside this control's (zero) width and clipped away.
        ClipToBounds = true;
    }

    /// <summary>Whether the child fitted at the last measure and is shown.</summary>
    public bool IsShowing { get; private set; } = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child)
        {
            return default;
        }

        child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var desired = child.DesiredSize;
        IsShowing = desired.Width <= availableSize.Width;
        return IsShowing ? desired : new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            child.Arrange(IsShowing
                ? new Rect(finalSize)
                : new Rect(finalSize.Width, 0, child.DesiredSize.Width, child.DesiredSize.Height));
        }

        return finalSize;
    }
}
