using Helm.Core.Sensors;

namespace Helm.Core.Tests;

public sealed class PciAddressTests
{
    [Theory]
    [InlineData("00000000:01:00.0", 0, 1, 0, 0)]
    [InlineData("0000:01:00.0", 0, 1, 0, 0)]
    [InlineData("00000000:0A:1F.7", 0, 0x0a, 0x1f, 7)]
    [InlineData("0000:c1:00.1", 0, 0xc1, 0, 1)]
    [InlineData("0001:FF:03.2", 1, 0xff, 3, 2)]
    [InlineData("  00000000:65:00.0 ", 0, 0x65, 0, 0)]
    [InlineData("0000FFFF:01:00.0", 0xffff, 1, 0, 0)]
    [InlineData("10000:e1:00.0", 0x10000, 0xe1, 0, 0)] // Intel VMD domain in sysfs
    [InlineData("00010000:01:00.0", 0x10000, 1, 0, 0)]
    public void Parses_valid_bus_ids(string text, int domain, int bus, int device, int function)
    {
        Assert.True(PciAddress.TryParse(text, out var address));
        Assert.Equal(new PciAddress((uint)domain, (byte)bus, (byte)device, (byte)function), address);
    }

    [Fact]
    public void Wide_domain_round_trips_through_the_component_id()
    {
        Assert.True(PciAddress.TryParse("10000:e1:00.0", out var address));
        Assert.Equal("gpu/pci-10000:e1:00.0", ComponentIds.GpuByPci(address).Value);
    }

    [Fact]
    public void Nvml_bus_id_maps_to_the_shared_gpu_component_id()
    {
        Assert.True(PciAddress.TryParse("00000000:01:00.0", out var address));
        Assert.Equal("gpu/pci-0000:01:00.0", ComponentIds.GpuByPci(address).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("01:00.0")]
    [InlineData("0000:01:00")]
    [InlineData("0000:01:00.")]
    [InlineData(":01:00.0")]
    [InlineData("0000::00.0")]
    [InlineData("0000:01:.0")]
    [InlineData("0000:001:00.0")]
    [InlineData("0000:01:000.0")]
    [InlineData("0000:01:00.00")]
    [InlineData("0000:01:20.0")] // device above 31
    [InlineData("0000:01:00.8")] // function above 7
    [InlineData("000000000:01:00.0")] // more than 8 domain digits
    [InlineData("0000:0g:00.0")]
    [InlineData("0000:-1:00.0")]
    [InlineData("0000:01:00.0:1")]
    public void Rejects_malformed_bus_ids(string text)
    {
        Assert.False(PciAddress.TryParse(text, out var address));
        Assert.Equal(default, address);
    }
}
