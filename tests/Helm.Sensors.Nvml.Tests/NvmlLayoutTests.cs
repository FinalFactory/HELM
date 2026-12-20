using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Helm.Sensors.Nvml.Tests;

/// <summary>Struct sizes must match nvml.h exactly, or NVML writes past the managed buffer.</summary>
public sealed class NvmlLayoutTests
{
    [Fact]
    public void Pci_info_matches_nvml_h() =>
        // busIdLegacy[16] + 5 × unsigned int + busId[32]
        Assert.Equal(68, Unsafe.SizeOf<NvmlPciInfo>());

    [Fact]
    public void Utilization_matches_nvml_h() => Assert.Equal(8, Unsafe.SizeOf<NvmlUtilization>());

    [Fact]
    public void Memory_matches_nvml_h() => Assert.Equal(24, Unsafe.SizeOf<NvmlMemory>());

    [Fact]
    public void Memory_v2_matches_nvml_h_and_its_version_macro()
    {
        // unsigned int version, 4 bytes padding, then 4 x unsigned long long.
        Assert.Equal(40, Unsafe.SizeOf<NvmlMemoryV2>());
        Assert.Equal(8, (int)Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Total)));
        Assert.Equal(16, (int)Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Reserved)));
        Assert.Equal(24, (int)Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Free)));
        Assert.Equal(32, (int)Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Used)));
        Assert.Equal(NvmlMemoryV2.Version2, (uint)Unsafe.SizeOf<NvmlMemoryV2>() | (2u << 24));
        Assert.Equal(0x02000028u, NvmlMemoryV2.Version2);
    }

    [Fact]
    public void Temperature_v1_matches_nvml_h_and_its_version_macro()
    {
        Assert.Equal(12, Unsafe.SizeOf<NvmlTemperature>());
        Assert.Equal(NvmlTemperature.Version1, (uint)Unsafe.SizeOf<NvmlTemperature>() | (1u << 24));
    }
}
