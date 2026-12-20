namespace Helm.App.ViewModels.History;

/// <summary>Which pinned moment.</summary>
public enum MomentSlot
{
    A,
    B,
}

/// <summary>
/// The marks shared by every graph on the History page: up to two pinned moments (A, then B to compare) and a
/// selected time range (being dragged, or finished and ready to zoom into). Moments are absolute times, so they stay
/// put while "now" moves and when the axis changes. UI thread only, like <see cref="Graphs.GraphCursor"/>.
/// </summary>
public sealed class MomentMarks
{
    public DateTimeOffset? PinA { get; private set; }

    public DateTimeOffset? PinB { get; private set; }

    /// <summary>Older end of the selected range, or null.</summary>
    public DateTimeOffset? SelectionStart { get; private set; }

    /// <summary>Newer end of the selected range, or null.</summary>
    public DateTimeOffset? SelectionEnd { get; private set; }

    /// <summary>True while the range is still being dragged.</summary>
    public bool IsSelecting { get; private set; }

    /// <summary>A finished selection that can be zoomed into.</summary>
    public bool HasSelection => SelectionStart is not null && !IsSelecting;

    /// <summary>Raised after any mark changed.</summary>
    public event Action? Changed;

    public DateTimeOffset? Get(MomentSlot slot) => slot == MomentSlot.A ? PinA : PinB;

    /// <summary>
    /// A click on a graph: the first pins A, the second pins B (compare), a third starts over with a new A. A finished
    /// selection is dropped, since the click means "this moment" rather than "that range".
    /// </summary>
    public void Pin(DateTimeOffset moment)
    {
        if (PinA is null)
        {
            PinA = moment;
        }
        else if (PinB is null)
        {
            PinB = moment;
        }
        else
        {
            PinA = moment;
            PinB = null;
        }

        SelectionStart = SelectionEnd = null;
        IsSelecting = false;
        Changed?.Invoke();
    }

    /// <summary>Removes one pin; removing A promotes B, so a single pin is always A.</summary>
    public void Unpin(MomentSlot slot)
    {
        if (slot == MomentSlot.A)
        {
            PinA = PinB;
        }

        PinB = null;
        Changed?.Invoke();
    }

    public void ClearPins()
    {
        if (PinA is null && PinB is null)
        {
            return;
        }

        PinA = PinB = null;
        Changed?.Invoke();
    }

    /// <summary>The range while it is dragged; the ends may come in either order.</summary>
    public void Preview(DateTimeOffset from, DateTimeOffset to) => SetSelection(from, to, selecting: true);

    /// <summary>The range at the end of a drag; the ends may come in either order.</summary>
    public void Select(DateTimeOffset from, DateTimeOffset to) => SetSelection(from, to, selecting: false);

    public void ClearSelection()
    {
        if (SelectionStart is null)
        {
            return;
        }

        SelectionStart = SelectionEnd = null;
        IsSelecting = false;
        Changed?.Invoke();
    }

    private void SetSelection(DateTimeOffset from, DateTimeOffset to, bool selecting)
    {
        SelectionStart = from <= to ? from : to;
        SelectionEnd = from <= to ? to : from;
        IsSelecting = selecting;
        Changed?.Invoke();
    }
}
