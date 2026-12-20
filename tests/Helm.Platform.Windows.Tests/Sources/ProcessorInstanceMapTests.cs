using System.Runtime.Versioning;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Sources;

/// <summary>
/// PDH "Processor Information" instance names are <c>&lt;NUMA node&gt;,&lt;index within the node&gt;</c> (the counter
/// set's own description says so), not <c>&lt;group&gt;,&lt;number&gt;</c>. These synthetic topologies are the shapes
/// where the two readings differ.
/// </summary>
public class ProcessorInstanceMapTests(ITestOutputHelper output)
{
    [Fact]
    public void Two_nodes_in_one_group_map_the_second_node_behind_the_first()
    {
        // Dual socket, 2 x 16 logical processors, one processor group: PDH reports 0,0..0,15 and 1,0..1,15.
        var groups = new ProcessorGroups([32]);
        var buffer = Concat(Node(0, (0x0000_FFFFUL, 0)), Node(1, (0xFFFF_0000UL, 0)));

        var map = ProcessorInstanceMap.FromRelationships(buffer, groups, out var problem);

        Assert.True(map is not null, problem);
        Assert.Equal(0, Parse(map, "0,0"));
        Assert.Equal(15, Parse(map, "0,15"));
        Assert.Equal(16, Parse(map, "1,0"));
        Assert.Equal(31, Parse(map, "1,15"));
        Assert.False(map.TryParseInstance("1,16", out _));
        Assert.False(map.TryParseInstance("0,16", out _));
    }

    [Fact]
    public void Four_nodes_in_two_groups_map_by_node_not_by_group()
    {
        // 128 logical processors in two groups of 64, four NUMA nodes of 32 (EPYC NPS2 x 2 sockets).
        var groups = new ProcessorGroups([64, 64]);
        var buffer = Concat(
            Node(0, (0x0000_0000_FFFF_FFFFUL, 0)),
            Node(1, (0xFFFF_FFFF_0000_0000UL, 0)),
            Node(2, (0x0000_0000_FFFF_FFFFUL, 1)),
            Node(3, (0xFFFF_FFFF_0000_0000UL, 1)));

        var map = ProcessorInstanceMap.FromRelationships(buffer, groups, out var problem);

        Assert.True(map is not null, problem);
        Assert.Equal(5, Parse(map, "0,5"));
        Assert.Equal(37, Parse(map, "1,5"));
        Assert.Equal(69, Parse(map, "2,5"));
        Assert.Equal(127, Parse(map, "3,31"));
        Assert.False(map.TryParseInstance("1,32", out _));
    }

    [Fact]
    public void Groups_that_are_nodes_map_like_group_numbering()
    {
        // The common 2-socket shape where groups and nodes coincide: both readings agree.
        var groups = new ProcessorGroups([64, 32]);
        var buffer = Concat(Node(0, (ulong.MaxValue, 0)), Node(1, (0xFFFF_FFFFUL, 1)));

        var map = ProcessorInstanceMap.FromRelationships(buffer, groups, out var problem);

        Assert.True(map is not null, problem);
        Assert.Equal(0, Parse(map, "0,0"));
        Assert.Equal(63, Parse(map, "0,63"));
        Assert.Equal(69, Parse(map, "1,5"));
        Assert.False(map.TryParseInstance("1,32", out _));
        Assert.False(map.TryParseInstance("2,0", out _));
    }

    [Fact]
    public void A_node_spanning_two_groups_is_indexed_in_processor_order()
    {
        // Windows 11 / Server 2022 RelationNumaNodeEx: one node may list several group masks.
        var groups = new ProcessorGroups([64, 64]);
        var buffer = Concat(
            Node(0, (0x0000_0000_FFFF_FFFFUL, 0)),
            Node(1, (0xFFFF_FFFF_0000_0000UL, 0), (0x0000_0000_FFFF_FFFFUL, 1)),
            Node(2, (0xFFFF_FFFF_0000_0000UL, 1)));

        var map = ProcessorInstanceMap.FromRelationships(buffer, groups, out var problem);

        Assert.True(map is not null, problem);
        Assert.Equal(32, Parse(map, "1,0"));
        Assert.Equal(63, Parse(map, "1,31"));
        Assert.Equal(64, Parse(map, "1,32"));
        Assert.Equal(95, Parse(map, "1,63"));
        Assert.Equal(96, Parse(map, "2,0"));
    }

    [Fact]
    public void Aggregates_and_malformed_names_are_rejected()
    {
        var groups = new ProcessorGroups([4]);
        var map = ProcessorInstanceMap.FromRelationships(Node(0, (0xFUL, 0)), groups, out var problem);

        Assert.True(map is not null, problem);
        Assert.Equal(3, Parse(map, "0,3"));
        Assert.False(map.TryParseInstance("_Total", out _));
        Assert.False(map.TryParseInstance("0,_Total", out _));
        Assert.False(map.TryParseInstance(",1", out _));
        Assert.False(map.TryParseInstance("-1,1", out _));
        Assert.False(map.TryParseInstance("0,", out _));
        Assert.False(map.TryParseInstance("99999999999,0", out _));
    }

    [Fact]
    public void Nodes_that_do_not_cover_every_processor_are_rejected()
    {
        var groups = new ProcessorGroups([32]);

        Assert.Null(ProcessorInstanceMap.FromRelationships(Node(0, (0xFFFFUL, 0)), groups, out var missing));
        output.WriteLine(missing);
        Assert.NotNull(missing);

        var overlapping = Concat(Node(0, (0xFFFF_FFFFUL, 0)), Node(1, (0x1UL, 0)));
        Assert.Null(ProcessorInstanceMap.FromRelationships(overlapping, groups, out var twice));
        output.WriteLine(twice);
        Assert.NotNull(twice);
    }

    [Fact]
    public void Older_windows_reports_group_count_zero_with_one_valid_mask()
    {
        // Before Windows 11 / Server 2022 the GroupCount field was reserved (0) and only GroupMask was valid.
        var groups = new ProcessorGroups([8]);
        var buffer = Concat(Node(0, (0x0FUL, 0)), Node(1, (0xF0UL, 0)));
        BitConverter.TryWriteBytes(buffer.AsSpan(30), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(Node(0, (0x0FUL, 0)).Length + 30), (ushort)0);

        var map = ProcessorInstanceMap.FromRelationships(buffer, groups, out var problem);

        Assert.True(map is not null, problem);
        Assert.Equal(4, Parse(map, "1,0"));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void This_machine_has_a_valid_map_and_pdh_names_cover_every_processor()
    {
        var groups = ProcessorGroups.Query();
        var map = ProcessorInstanceMap.Query(groups, out var problem);
        Assert.True(map is not null, problem);
        output.WriteLine($"{groups.LogicalProcessorCount} logical processors, {groups.GroupCount} group(s), "
            + $"{map.NodeCount} NUMA node(s)");
    }

    private static int Parse(ProcessorInstanceMap map, string instance)
    {
        Assert.True(map.TryParseInstance(instance, out var index), instance);
        return index;
    }

    private static byte[] Concat(params byte[][] entries) => entries.SelectMany(static e => e).ToArray();

    /// <summary>
    /// One SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX record with a NUMA_NODE_RELATIONSHIP (64-bit layout):
    /// NodeNumber at 8, GroupCount at 30, GROUP_AFFINITY array (16 bytes each) from 32.
    /// </summary>
    private static byte[] Node(uint number, params (ulong Mask, ushort Group)[] masks)
    {
        var entry = new byte[32 + (16 * masks.Length)];
        BitConverter.TryWriteBytes(entry.AsSpan(0), RelationNumaNodeEx);
        BitConverter.TryWriteBytes(entry.AsSpan(4), entry.Length);
        BitConverter.TryWriteBytes(entry.AsSpan(8), number);
        BitConverter.TryWriteBytes(entry.AsSpan(30), (ushort)masks.Length);
        for (var i = 0; i < masks.Length; i++)
        {
            BitConverter.TryWriteBytes(entry.AsSpan(32 + (16 * i)), masks[i].Mask);
            BitConverter.TryWriteBytes(entry.AsSpan(40 + (16 * i)), masks[i].Group);
        }

        return entry;
    }
}
