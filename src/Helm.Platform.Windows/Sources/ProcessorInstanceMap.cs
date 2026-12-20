using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Versioning;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Maps PDH <c>Processor Information</c> instance names to HELM's flat logical processor index.
/// </summary>
/// <remarks>
/// The names are <c>&lt;NUMA node&gt;,&lt;zero-based index of the processor within that node&gt;</c>, as the counter set's
/// own description says (read on Windows 11 26200: "the first number is the NUMA node, the second the zero-based index of
/// the processor within the node; without NUMA nodes the first number is 0"). They are not
/// <c>&lt;group&gt;,&lt;number in group&gt;</c>: the two only agree when every group is one node. The index within a node
/// counts the node's processors in ascending (group, number) order, which is ascending flat index. A node may span several
/// groups on Windows 11 / Server 2022 (<c>RelationNumaNodeEx</c>); older Windows lists one group per node.
/// Not verifiable on the development machine (one node, one group); covered by synthetic topologies in the tests.
/// </remarks>
internal sealed class ProcessorInstanceMap
{
    // Flat logical indexes of each node's processors in ascending order, indexed by node number; null for numbers without
    // processors. Jagged arrays so parsing a name allocates nothing.
    private readonly int[]?[] _nodes;

    private ProcessorInstanceMap(int[]?[] nodes)
    {
        _nodes = nodes;
        NodeCount = nodes.Count(static n => n is not null);
    }

    /// <summary>NUMA nodes that have processors.</summary>
    public int NodeCount { get; }

    /// <summary>Reads the NUMA topology of this machine; null with a reason when it cannot be mapped.</summary>
    [SupportedOSPlatform("windows")]
    public static ProcessorInstanceMap? Query(ProcessorGroups groups, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var buffer = ProcessorGroups.QueryRelationships(RelationNumaNodeEx) ??
            ProcessorGroups.QueryRelationships(RelationNumaNode);
        if (buffer is null)
        {
            problem = "GetLogicalProcessorInformationEx(RelationNumaNode) failed.";
            return null;
        }

        return FromRelationships(buffer, groups, out problem);
    }

    /// <summary>
    /// Builds the map from a <c>GetLogicalProcessorInformationEx(RelationNumaNode[Ex])</c> buffer. Null with a reason
    /// unless every logical processor belongs to exactly one node: a partial or overlapping map would put clocks on the
    /// wrong processors.
    /// </summary>
    public static ProcessorInstanceMap? FromRelationships(ReadOnlySpan<byte> buffer, ProcessorGroups groups,
        out string? problem)
    {
        ArgumentNullException.ThrowIfNull(groups);
        const int nodeNumberOffset = 8;
        var nodes = new SortedDictionary<int, List<int>>();
        var offset = 0;
        while (offset + 8 <= buffer.Length)
        {
            var entry = buffer[offset..];
            var relationship = BinaryPrimitives.ReadInt32LittleEndian(entry);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            if (size < 8 || size > entry.Length)
            {
                break;
            }

            if (relationship is RelationNumaNode or RelationNumaNodeEx && size >= nodeNumberOffset + 4)
            {
                var number = BinaryPrimitives.ReadUInt32LittleEndian(entry[nodeNumberOffset..]);
                if (number > ushort.MaxValue)
                {
                    problem = string.Create(CultureInfo.InvariantCulture, $"NUMA node number {number} is out of range.");
                    return null;
                }

                if (!nodes.TryGetValue((int)number, out var processors))
                {
                    processors = [];
                    nodes.Add((int)number, processors);
                }

                groups.AddProcessors(entry[..size], processors);
            }

            offset += size;
        }

        var owner = new int[groups.LogicalProcessorCount];
        Array.Fill(owner, -1);
        foreach (var (number, processors) in nodes)
        {
            foreach (var index in processors)
            {
                if (owner[index] >= 0)
                {
                    problem = string.Create(CultureInfo.InvariantCulture,
                        $"logical processor {index} is in NUMA node {owner[index]} and {number}.");
                    return null;
                }

                owner[index] = number;
            }
        }

        var unassigned = Array.IndexOf(owner, -1);
        if (unassigned >= 0)
        {
            problem = string.Create(CultureInfo.InvariantCulture,
                $"logical processor {unassigned} is in no NUMA node ({nodes.Count} node(s) reported).");
            return null;
        }

        var map = new int[]?[nodes.Count == 0 ? 0 : nodes.Keys.Max() + 1];
        foreach (var (number, processors) in nodes)
        {
            processors.Sort();
            map[number] = [.. processors];
        }

        problem = null;
        return new ProcessorInstanceMap(map);
    }

    /// <summary>
    /// Parses an instance name such as <c>1,3</c> into the flat index without allocating. Aggregates (<c>_Total</c>,
    /// <c>0,_Total</c>) and names outside the topology return false.
    /// </summary>
    public bool TryParseInstance(ReadOnlySpan<char> instance, out int index)
    {
        index = -1;
        var comma = instance.IndexOf(',');
        if (comma <= 0 ||
            !int.TryParse(instance[..comma], NumberStyles.None, CultureInfo.InvariantCulture, out var node) ||
            !int.TryParse(instance[(comma + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var position) ||
            (uint)node >= (uint)_nodes.Length || _nodes[node] is not { } processors ||
            (uint)position >= (uint)processors.Length)
        {
            return false;
        }

        index = processors[position];
        return true;
    }
}
