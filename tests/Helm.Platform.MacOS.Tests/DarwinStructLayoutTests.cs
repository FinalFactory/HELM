using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Tests;

/// <summary>
/// Pins the managed mirrors to the C layouts. Expected offsets were worked out by hand from apple-oss-distributions/xnu
/// (main): osfmk/mach/vm_statistics.h, bsd/net/if_var.h (if_data64 under #pragma pack(4)), bsd/net/if.h,
/// bsd/net/if_dl.h, bsd/net/if_mib.h, bsd/sys/sysctl.h, bsd/sys/_types/_timeval.h. Sizes of if_msghdr2 (0xa0), if_data64 (0x80) and
/// sockaddr_dl (0x14 with sdl_data[12]) also match golang.org/x/sys unix/ztypes_darwin_arm64.go.
/// </summary>
public sealed class DarwinStructLayoutTests
{
    [Theory]
    [InlineData(nameof(VmStatistics64.FreeCount), 0)]
    [InlineData(nameof(VmStatistics64.ActiveCount), 4)]
    [InlineData(nameof(VmStatistics64.InactiveCount), 8)]
    [InlineData(nameof(VmStatistics64.WireCount), 12)]
    [InlineData(nameof(VmStatistics64.ZeroFillCount), 16)]
    [InlineData(nameof(VmStatistics64.Purges), 80)]
    [InlineData(nameof(VmStatistics64.PurgeableCount), 88)]
    [InlineData(nameof(VmStatistics64.SpeculativeCount), 92)]
    [InlineData(nameof(VmStatistics64.Decompressions), 96)]
    [InlineData(nameof(VmStatistics64.Swapouts), 120)]
    [InlineData(nameof(VmStatistics64.CompressorPageCount), 128)]
    [InlineData(nameof(VmStatistics64.ThrottledCount), 132)]
    [InlineData(nameof(VmStatistics64.ExternalPageCount), 136)]
    [InlineData(nameof(VmStatistics64.InternalPageCount), 140)]
    [InlineData(nameof(VmStatistics64.TotalUncompressedPagesInCompressor), 144)]
    [InlineData(nameof(VmStatistics64.SwappedCount), 152)]
    public void VmStatistics64_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<VmStatistics64>(field));

    [Fact]
    public void VmStatistics64_size_and_counts_match_header()
    {
        Assert.Equal(160, Unsafe.SizeOf<VmStatistics64>());
        Assert.Equal(160, Marshal.SizeOf<VmStatistics64>());
        Assert.Equal(40u, VmStatistics64.Rev2Count); // HOST_VM_INFO64_COUNT
        Assert.Equal(38u, VmStatistics64.Rev1Count); // offsetof(swapped_count) / sizeof(integer_t)
    }

    [Theory]
    [InlineData(nameof(IfData64.Type), 0)]
    [InlineData(nameof(IfData64.Mtu), 8)]
    [InlineData(nameof(IfData64.Metric), 12)]
    [InlineData(nameof(IfData64.Baudrate), 16)]
    [InlineData(nameof(IfData64.InputPackets), 24)]
    [InlineData(nameof(IfData64.InputErrors), 32)]
    [InlineData(nameof(IfData64.OutputPackets), 40)]
    [InlineData(nameof(IfData64.InputBytes), 64)]
    [InlineData(nameof(IfData64.OutputBytes), 72)]
    [InlineData(nameof(IfData64.NoProtocol), 104)]
    [InlineData(nameof(IfData64.ReceiveTiming), 112)]
    [InlineData(nameof(IfData64.LastChange), 120)]
    public void IfData64_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<IfData64>(field));

    [Theory]
    [InlineData(nameof(IfMsgHeader2.MessageLength), 0)]
    [InlineData(nameof(IfMsgHeader2.Version), 2)]
    [InlineData(nameof(IfMsgHeader2.MessageType), 3)]
    [InlineData(nameof(IfMsgHeader2.Addresses), 4)]
    [InlineData(nameof(IfMsgHeader2.Flags), 8)]
    [InlineData(nameof(IfMsgHeader2.Index), 12)]
    [InlineData(nameof(IfMsgHeader2.SendQueueLength), 16)]
    [InlineData(nameof(IfMsgHeader2.Timer), 28)]
    [InlineData(nameof(IfMsgHeader2.Data), 32)]
    public void IfMsgHeader2_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<IfMsgHeader2>(field));

    [Theory]
    [InlineData(nameof(IfMibData.Name), 0)]
    [InlineData(nameof(IfMibData.PromiscuousCount), 16)]
    [InlineData(nameof(IfMibData.Flags), 20)]
    [InlineData(nameof(IfMibData.SendQueueDrops), 32)]
    [InlineData(nameof(IfMibData.Filler), 36)]
    [InlineData(nameof(IfMibData.Data), 52)]
    public void IfMibData_matches_header(string field, int offset) =>
        Assert.Equal(offset, (int)Marshal.OffsetOf<IfMibData>(field));

    [Fact]
    public void IfMibData_size_matches_header() =>
        // char[IFNAMSIZ] + 5 unsigned int + unsigned int[4] + if_data64 (128, 4-byte aligned): no tail padding.
        Assert.Equal(180, Unsafe.SizeOf<IfMibData>());

    [Fact]
    public void Network_struct_sizes_match_header()
    {
        Assert.Equal(128, Unsafe.SizeOf<IfData64>());
        Assert.Equal(160, Unsafe.SizeOf<IfMsgHeader2>());
        Assert.Equal(8, Unsafe.SizeOf<SockaddrDlHeader>());
        Assert.Equal(5, (int)Marshal.OffsetOf<SockaddrDlHeader>(nameof(SockaddrDlHeader.NameLength)));
        Assert.Equal(8, Unsafe.SizeOf<Timeval32>());
    }

    [Fact]
    public void Sysctl_struct_layouts_match_header()
    {
        Assert.Equal(32, Unsafe.SizeOf<XswUsage>());
        Assert.Equal(16, (int)Marshal.OffsetOf<XswUsage>(nameof(XswUsage.Used)));
        Assert.Equal(24, (int)Marshal.OffsetOf<XswUsage>(nameof(XswUsage.PageSize)));

        // LP64 struct timeval: 8-byte tv_sec, 4-byte tv_usec, padded to 16.
        Assert.Equal(16, Unsafe.SizeOf<Timeval>());
        Assert.Equal(8, (int)Marshal.OffsetOf<Timeval>(nameof(Timeval.Microseconds)));
    }
}
