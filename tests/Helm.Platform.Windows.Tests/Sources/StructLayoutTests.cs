using System.Runtime.CompilerServices;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Sources;

/// <summary>Sizes and offsets of the hand-written interop structs, from the Windows SDK headers (64-bit).</summary>
public class StructLayoutTests
{
    [WindowsFact]
    public void Struct_sizes_match_the_windows_sdk()
    {
        Assert.Equal(8, nint.Size);
        Assert.Equal(1352, Unsafe.SizeOf<MibIfRow2>());
        Assert.Equal(8, Unsafe.SizeOf<MibIfTable2>());
        Assert.Equal(88, Unsafe.SizeOf<DiskPerformance>());
        Assert.Equal(48, Unsafe.SizeOf<SystemProcessorPerformanceInfo>());
        Assert.Equal(48, Unsafe.SizeOf<SystemTimeOfDayInfo>());
        Assert.Equal(16, Unsafe.SizeOf<SystemPageFileInfoHead>());
        Assert.Equal(64, Unsafe.SizeOf<MemoryStatusEx>());
        Assert.Equal(104, Unsafe.SizeOf<PerformanceInformation>());
        Assert.Equal(276, Unsafe.SizeOf<RtlOsVersionInfo>());
        Assert.Equal(12, Unsafe.SizeOf<StoragePropertyQuery>());
        Assert.Equal(36, Unsafe.SizeOf<StorageDeviceDescriptorHead>());
        Assert.Equal(32, Unsafe.SizeOf<DiskGeometryExHead>());
        Assert.Equal(8, Unsafe.SizeOf<StorageHotplugInfo>());
        Assert.Equal(64, Unsafe.SizeOf<SystemFileCacheInfo>());
        Assert.Equal(24, Unsafe.SizeOf<ProcessorPowerInformation>());
    }

    [WindowsFact]
    public unsafe void MibIfRow2_offsets_match_netioapi()
    {
        var row = default(MibIfRow2);
        var start = (byte*)&row;
        Assert.Equal(8, (byte*)&row.InterfaceIndex - start);
        Assert.Equal(12, (byte*)&row.InterfaceGuid - start);
        Assert.Equal(28, (byte*)row.Alias - start);
        Assert.Equal(542, (byte*)row.Description - start);
        Assert.Equal(1128, (byte*)&row.Type - start);
        Assert.Equal(1152, (byte*)&row.InterfaceAndOperStatusFlags - start);
        Assert.Equal(1156, (byte*)&row.OperStatus - start);
        Assert.Equal(1200, (byte*)&row.ReceiveLinkSpeed - start);
        Assert.Equal(1208, (byte*)&row.InOctets - start);
        Assert.Equal(1224, (byte*)&row.InNUcastPkts - start);
        Assert.Equal(1280, (byte*)&row.OutOctets - start);
        Assert.Equal(1296, (byte*)&row.OutNUcastPkts - start);
        Assert.Equal(1344, (byte*)&row.OutQLen - start);
    }

    [WindowsFact]
    public unsafe void Other_offsets_match_the_windows_sdk()
    {
        var disk = default(DiskPerformance);
        Assert.Equal(32, (byte*)&disk.IdleTime - (byte*)&disk);
        Assert.Equal(40, (byte*)&disk.ReadCount - (byte*)&disk);
        Assert.Equal(56, (byte*)&disk.QueryTime - (byte*)&disk);

        var descriptor = default(StorageDeviceDescriptorHead);
        Assert.Equal(12, (byte*)&descriptor.VendorIdOffset - (byte*)&descriptor);
        Assert.Equal(28, (byte*)&descriptor.BusType - (byte*)&descriptor);

        var geometry = default(DiskGeometryExHead);
        Assert.Equal(24, (byte*)&geometry.DiskSize - (byte*)&geometry);

        var performance = default(PerformanceInformation);
        Assert.Equal(8, (byte*)&performance.CommitTotal - (byte*)&performance);
        Assert.Equal(48, (byte*)&performance.SystemCache - (byte*)&performance);
        Assert.Equal(80, (byte*)&performance.PageSize - (byte*)&performance);

        var cpu = default(SystemProcessorPerformanceInfo);
        Assert.Equal(24, (byte*)&cpu.DpcTime - (byte*)&cpu);
        Assert.Equal(32, (byte*)&cpu.InterruptTime - (byte*)&cpu);
    }
}
