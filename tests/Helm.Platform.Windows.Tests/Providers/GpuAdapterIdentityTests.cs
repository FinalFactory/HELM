using Helm.Core.Sensors;
using Helm.Platform.Windows.Providers;

namespace Helm.Platform.Windows.Tests.Providers;

/// <summary>
/// Component ids of GPUs must survive restarts: adapter LUIDs are reallocated every boot and after a driver restart,
/// so they are only the last resort.
/// </summary>
public class GpuAdapterIdentityTests
{
    private const string AdrenoPath = @"ACPI\QCOM0C36\2&daba3ff&0";

    [Fact]
    public void Pci_gpus_are_keyed_by_pci_address()
    {
        var info = Adapter(new PciAddress(0, 1, 0, 0), @"PCI\VEN_10DE&DEV_2684&SUBSYS_F29710B0&REV_A1\4&1babdf5b&0&0009");

        Assert.Equal("gpu/pci-0000:01:00.0", info.ComponentId.Value);
        Assert.Equal(GpuIdKind.Pci, info.IdKind);
    }

    [Fact]
    public void Soc_gpus_without_pci_address_are_keyed_by_device_instance_path()
    {
        // Regression: Windows on ARM (Adreno) has no PCI address, and the id fell back to the per-boot LUID.
        var info = Adapter(null, AdrenoPath);

        Assert.Equal("gpu/acpi_qcom0c36_2_daba3ff_0", info.ComponentId.Value);
        Assert.Equal(GpuIdKind.DeviceInstance, info.IdKind);
        Assert.DoesNotContain("luid", info.ComponentId.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_device_path_the_device_ids_are_the_key()
    {
        var info = Adapter(null, null) with { VendorId = 0x5143, DeviceId = 0x0C36, SubVendorId = 0x17AA, SubSystemId = 0x1234, RevisionId = 1 };

        Assert.Equal("gpu/ven_5143_dev_0c36_subsys_123417aa_rev_01", info.ComponentId.Value);
        Assert.Equal(GpuIdKind.DeviceIds, info.IdKind);
    }

    [Fact]
    public void Luid_is_the_last_resort_and_flagged_unstable()
    {
        var info = Adapter(null, null) with { VendorId = 0 };

        Assert.Equal("gpu/luid-0x00000000_0x0001b1d7", info.ComponentId.Value);
        Assert.Equal(GpuIdKind.Luid, info.IdKind);
    }

    [Theory]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM\ControlSet001\Enum\PCI\VEN_10DE&DEV_2684&SUBSYS_F29710B0&REV_A1\4&1babdf5b&0&0009\Device Parameters",
        @"PCI\VEN_10DE&DEV_2684&SUBSYS_F29710B0&REV_A1\4&1babdf5b&0&0009")]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM\ControlSet001\Enum\ROOT\BasicRender\0000\Device Parameters",
        @"ROOT\BasicRender\0000")]
    [InlineData(@"\Registry\Machine\System\CurrentControlSet\Enum\ACPI\QCOM0C36\2&daba3ff&0\Device Parameters",
        AdrenoPath)]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM\ControlSet001\Enum\PCI\VEN_1002&DEV_13C0\4&1&0", @"PCI\VEN_1002&DEV_13C0\4&1&0")]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0003",
        null)]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM\ControlSet001\Enum\\Device Parameters", null)]
    [InlineData("", null)]
    public void Device_instance_path_is_read_from_the_pnp_hardware_key(string key, string? expected) =>
        Assert.Equal(expected, GpuIdentity.ParseInstancePath(key));

    [Theory]
    [InlineData(null, true)]
    [InlineData(@"PCI\VEN_10DE&DEV_2684\4&1&0", true)]
    [InlineData(@"pci\ven_10de&dev_2684\4&1&0", true)]
    [InlineData(AdrenoPath, false)]
    [InlineData(@"ROOT\BasicRender\0000", false)]
    public void Pci_address_is_trusted_only_for_pci_enumerated_devices(string? path, bool expected) =>
        Assert.Equal(expected, GpuIdentity.IsPciEnumerated(path));

    [Theory]
    [InlineData(0x0020_000F_0023_E200L, "32.15.35.57856")]
    [InlineData(0x000A_0000_6590_4230L, "10.0.26000.16944")]
    [InlineData(0L, null)]
    public void Driver_version_is_four_16_bit_parts(long raw, string? expected) =>
        Assert.Equal(expected, GpuIdentity.FormatDriverVersion(raw));

    private static GpuAdapterInfo Adapter(PciAddress? address, string? instancePath) => new(
        Luid: 0x0001B1D7,
        Name: "GPU",
        Address: address,
        DeviceInstancePath: instancePath,
        IsSoftware: false,
        IsIndirectDisplay: false,
        VendorId: 0x5143,
        DeviceId: 0x0C36,
        SubVendorId: 0,
        SubSystemId: 0,
        RevisionId: 0,
        DedicatedVideoMemory: 0,
        SharedSystemMemory: 1UL << 30,
        DriverVersion: null);
}
