using Helm.App.ViewModels.SystemLists;

namespace Helm.App.ViewModels.Network;

/// <summary>
/// Sortable column headers of a network table ("REMOTE ↑" while sorted by it): a click sorts by the column, a second
/// click reverses. Numbers sort largest first; unknown values (NaN) always sort last, in either direction.
/// </summary>
public sealed class ColumnSort
{
    private readonly Action _changed;

    internal ColumnSort(IReadOnlyList<(string Key, string Title, bool DescendingFirst)> columns, string initial,
        Action changed)
    {
        _changed = changed;
        Columns = [.. columns.Select(c => new ListColumnViewModel(c.Key, c.Title, c.DescendingFirst, Sort))];
        Current = Columns.FirstOrDefault(c => c.Key == initial) ?? Columns[0];
        Descending = Current.DescendingFirst;
        RefreshHeaders();
    }

    public IReadOnlyList<ListColumnViewModel> Columns { get; }

    public ListColumnViewModel Current { get; private set; }

    public bool Descending { get; private set; }

    public ListColumnViewModel this[string key] => Columns.First(c => c.Key == key);

    /// <summary>Sorts rows by the current column; <paramref name="compare"/> compares ascending, ties keep <paramref name="tieBreak"/>.</summary>
    public void Apply<T>(List<T> rows, Func<T, T, string, int> compare, Comparison<T> tieBreak)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var key = Current.Key;
        var descending = Descending;
        rows.Sort((a, b) =>
        {
            var order = compare(a, b, key);
            return order == 0 ? tieBreak(a, b) : descending ? -order : order;
        });
    }

    /// <summary>Compares numbers ascending with NaN after every number, whichever way the column sorts.</summary>
    public int CompareNumbers(double a, double b)
    {
        var aMissing = double.IsNaN(a);
        var bMissing = double.IsNaN(b);
        if (aMissing || bMissing)
        {
            // Unknown last: the result is flipped back by a descending sort, so pre-flip it.
            var last = aMissing == bMissing ? 0 : aMissing ? 1 : -1;
            return Descending ? -last : last;
        }

        return a.CompareTo(b);
    }

    private void Sort(ListColumnViewModel column)
    {
        if (ReferenceEquals(column, Current))
        {
            Descending = !Descending;
        }
        else
        {
            Current = column;
            Descending = column.DescendingFirst;
        }

        RefreshHeaders();
        _changed();
    }

    private void RefreshHeaders()
    {
        foreach (var column in Columns)
        {
            column.Refresh(ReferenceEquals(column, Current), Descending);
        }
    }
}
