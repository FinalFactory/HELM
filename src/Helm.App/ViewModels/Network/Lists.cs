namespace Helm.App.ViewModels.Network;

/// <summary>List helpers of the network activity view models.</summary>
internal static class Lists
{
    /// <summary>
    /// Whether two lists hold the same items (by reference) in the same order. A view keeps its list when a scan
    /// changed nothing, so the table does not rebuild its rows every few seconds.
    /// </summary>
    public static bool SameItems<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
        where T : class
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!ReferenceEquals(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }
}
