namespace Helm.Platform.Linux.Sources;

/// <summary>
/// The device names of a procfs table (<c>/proc/diskstats</c>, <c>/proc/net/dev</c>) in file order, as seen at
/// discovery, with the slot each one was assigned in the source's device list (or -1 when the source ignores it).
/// Comparing each line's name bytes with the cached name at the same position detects an added, removed or
/// renamed device without allocating; the kernel keeps both tables in a stable order between changes.
/// </summary>
internal sealed class DeviceLineIndex
{
    private readonly byte[][] _names;
    private readonly int[] _slots;

    public DeviceLineIndex(IReadOnlyList<(byte[] Name, int Slot)> lines)
    {
        _names = new byte[lines.Count][];
        _slots = new int[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            (_names[i], _slots[i]) = lines[i];
        }
    }

    /// <summary>Number of named lines in the table.</summary>
    public int Count => _names.Length;

    /// <summary>
    /// Checks that line number <paramref name="position"/> (counting only named lines) still has the name it had
    /// at discovery, and returns its slot (-1 for an ignored device).
    /// </summary>
    /// <returns>False when the table changed: the caller must rediscover.</returns>
    public bool TryMatch(int position, ReadOnlySpan<byte> name, out int slot)
    {
        if (position < _names.Length && name.SequenceEqual(_names[position]))
        {
            slot = _slots[position];
            return true;
        }

        slot = -1;
        return false;
    }
}
