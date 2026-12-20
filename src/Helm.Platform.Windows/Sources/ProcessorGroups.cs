using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Maps Windows processor numbers (group, number in group) to HELM's flat logical index. Windows numbers logical
/// processors group by group, so the flat index is the number of active processors in all lower groups plus the
/// number within the group; Task Manager and <c>GetActiveProcessorCount(ALL_PROCESSOR_GROUPS)</c> use the same order.
/// </summary>
/// <remarks>
/// Assumes each group's active processors are numbered 0..count-1 without holes, which is how Windows assigns them
/// unless processors are hot-removed (not supported on client Windows).
/// </remarks>
internal sealed class ProcessorGroups
{
    private readonly int[] _offsets;
    private readonly int[] _counts;

    /// <param name="counts">Active processor count of each group, in group order.</param>
    public ProcessorGroups(ReadOnlySpan<int> counts)
    {
        ArgumentOutOfRangeException.ThrowIfZero(counts.Length, nameof(counts));
        _counts = counts.ToArray();
        _offsets = new int[counts.Length];
        var total = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(counts[i], nameof(counts));
            _offsets[i] = total;
            total += counts[i];
        }

        ArgumentOutOfRangeException.ThrowIfZero(total, nameof(counts));
        LogicalProcessorCount = total;
    }

    public int GroupCount => _counts.Length;

    public int LogicalProcessorCount { get; }

    public int MaxGroupSize => _counts.Max();

    public int GetOffset(int group) => _offsets[group];

    public int GetCount(int group) => _counts[group];

    /// <summary>
    /// Flat index of processor <paramref name="number"/> in <paramref name="group"/>, or false if there is none.
    /// </summary>
    public bool TryGetLogicalIndex(int group, int number, out int index)
    {
        if ((uint)group < (uint)_counts.Length && (uint)number < (uint)_counts[group])
        {
            index = _offsets[group] + number;
            return true;
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Appends the flat index of every processor in the <c>GROUP_AFFINITY</c> array of one
    /// <c>SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX</c> record (<c>PROCESSOR_RELATIONSHIP</c> or
    /// <c>NUMA_NODE_RELATIONSHIP</c>: both keep <c>GroupCount</c> at byte 30 and the masks from byte 32).
    /// Processors outside the active groups are skipped.
    /// </summary>
    /// <param name="record">Exactly one record, as long as its <c>Size</c> field says.</param>
    /// <param name="target">Receives the flat indexes, in mask order.</param>
    internal void AddProcessors(ReadOnlySpan<byte> record, List<int> target)
    {
        const int groupCountOffset = 30;
        const int groupMaskOffset = 32;
        var affinitySize = nint.Size == 8 ? 16 : 12;
        if (record.Length < groupMaskOffset + affinitySize)
        {
            return;
        }

        // NUMA_NODE_RELATIONSHIP before Windows 11 / Server 2022: GroupCount was reserved (0), GroupMask is valid.
        int groupCount = Math.Max((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(record[groupCountOffset..]));
        for (var g = 0; g < groupCount && groupMaskOffset + ((g + 1) * affinitySize) <= record.Length; g++)
        {
            var affinity = record.Slice(groupMaskOffset + (g * affinitySize), affinitySize);
            var mask = nint.Size == 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(affinity)
                : BinaryPrimitives.ReadUInt32LittleEndian(affinity);
            int group = BinaryPrimitives.ReadUInt16LittleEndian(affinity[nint.Size..]);
            for (var bit = 0; mask != 0; bit++, mask >>= 1)
            {
                if ((mask & 1) != 0 && TryGetLogicalIndex(group, bit, out var index))
                {
                    target.Add(index);
                }
            }
        }
    }

    /// <summary>
    /// Reads <c>GetLogicalProcessorInformationEx(<paramref name="relationship"/>)</c>, or null when the call fails
    /// (for example an older Windows that does not know the relationship).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static unsafe byte[]? QueryRelationships(int relationship)
    {
        uint length = 0;
        _ = GetLogicalProcessorInformationEx(relationship, null, ref length);
        for (var attempt = 0; attempt < 3 && length > 0; attempt++)
        {
            var buffer = new byte[length];
            fixed (byte* pointer = buffer)
            {
                if (GetLogicalProcessorInformationEx(relationship, pointer, ref length))
                {
                    return buffer.AsSpan(0, (int)length).ToArray();
                }
            }

            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
            {
                break;
            }
        }

        return null;
    }

    /// <summary>Reads the active processor groups of this machine.</summary>
    [SupportedOSPlatform("windows")]
    public static ProcessorGroups Query()
    {
        var groupCount = GetActiveProcessorGroupCount();
        if (groupCount == 0)
        {
            throw new InvalidOperationException("GetActiveProcessorGroupCount returned 0.");
        }

        Span<int> counts = stackalloc int[groupCount];
        var sum = 0;
        for (var group = 0; group < groupCount; group++)
        {
            counts[group] = (int)GetActiveProcessorCount((ushort)group);
            sum += counts[group];
        }

        var all = (int)GetActiveProcessorCount(AllProcessorGroups);
        if (all != sum)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"Processor groups add up to {sum} processors, but {all} are active."));
        }

        return new ProcessorGroups(counts);
    }
}
