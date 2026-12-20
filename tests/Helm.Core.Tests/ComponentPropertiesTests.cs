using System.Globalization;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

/// <summary>Well-known property keys, their formats and the typed readers on <see cref="HardwareComponent"/>.</summary>
public sealed class ComponentPropertiesTests
{
    [Fact]
    public void Well_known_keys_have_their_documented_spelling()
    {
        Assert.Equal("key", ComponentProperties.Key);
        Assert.Equal("model", ComponentProperties.Model);
        Assert.Equal("vendor", ComponentProperties.Vendor);
        Assert.Equal("description", ComponentProperties.Description);
        Assert.Equal("driver", ComponentProperties.Driver);
        Assert.Equal("serial", ComponentProperties.SerialNumber);
        Assert.Equal("uuid", ComponentProperties.Uuid);
        Assert.Equal("pci-address", ComponentProperties.PciAddress);
        Assert.Equal("pci-vendor-id", ComponentProperties.PciVendorId);
        Assert.Equal("pci-device-id", ComponentProperties.PciDeviceId);
        Assert.Equal("capacity-bytes", ComponentProperties.CapacityBytes);
        Assert.Equal("dedicated-memory-bytes", ComponentProperties.DedicatedMemoryBytes);
        Assert.Equal("shared-memory-bytes", ComponentProperties.SharedMemoryBytes);
        Assert.Equal("power-limit-watts", ComponentProperties.PowerLimitWatts);
        Assert.Equal("interface-kind", ComponentProperties.InterfaceKind);
        Assert.Equal("logical-processors", ComponentProperties.LogicalProcessors);
        Assert.Equal("physical-cores", ComponentProperties.PhysicalCores);
    }

    [Theory]
    [InlineData((ushort)0x10DE, "10de")]
    [InlineData((ushort)0x2684, "2684")]
    [InlineData((ushort)0x8086, "8086")]
    [InlineData((ushort)0x0001, "0001")]
    [InlineData((ushort)0xFFFF, "ffff")]
    public void Pci_ids_are_four_lower_case_hex_digits_without_prefix(ushort id, string expected)
    {
        Assert.Equal(expected, ComponentProperties.FormatPciId(id));
    }

    [Fact]
    public void Numbers_are_formatted_invariantly()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            // ',' for decimals and '.' for thousands; built by hand because globalization is invariant.
            var german = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            german.NumberFormat.NumberDecimalSeparator = ",";
            german.NumberFormat.NumberGroupSeparator = ".";
            CultureInfo.CurrentCulture = german;
            Assert.Equal("25310527488", ComponentProperties.FormatInteger(25_310_527_488));
            Assert.Equal("18446744073709551615", ComponentProperties.FormatInteger(ulong.MaxValue));
            Assert.Equal("450.5", ComponentProperties.FormatNumber(450.5));
            Assert.Equal("0.1", ComponentProperties.FormatNumber(0.1));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Typed_helpers_read_well_formed_values()
    {
        var gpu = BuildComponent(new Dictionary<string, string>
        {
            [ComponentProperties.Model] = "RTX 4090",
            [ComponentProperties.DedicatedMemoryBytes] = ComponentProperties.FormatInteger(25_757_220_864),
            [ComponentProperties.PowerLimitWatts] = ComponentProperties.FormatNumber(450.5),
            [ComponentProperties.PciAddress] = new PciAddress(0x10000, 1, 0, 0).ToString(),
            [ComponentProperties.PciVendorId] = ComponentProperties.FormatPciId(0x10DE),
        });

        Assert.Equal("RTX 4090", gpu.GetProperty(ComponentProperties.Model));
        Assert.Null(gpu.GetProperty(ComponentProperties.Driver));
        Assert.True(gpu.TryGetUInt64(ComponentProperties.DedicatedMemoryBytes, out var memory));
        Assert.Equal(25_757_220_864UL, memory);
        Assert.True(gpu.TryGetDouble(ComponentProperties.PowerLimitWatts, out var watts));
        Assert.Equal(450.5, watts);
        Assert.True(gpu.TryGetPciAddress(out var address));
        Assert.Equal(new PciAddress(0x10000, 1, 0, 0), address);
        Assert.Equal("10de", gpu.GetProperty(ComponentProperties.PciVendorId));
    }

    [Fact]
    public void Typed_helpers_reject_missing_and_malformed_values()
    {
        var component = BuildComponent(new Dictionary<string, string>
        {
            [ComponentProperties.CapacityBytes] = "0x100",
            [ComponentProperties.LogicalProcessors] = "-4",
            [ComponentProperties.PhysicalCores] = "1.000",
            [ComponentProperties.SharedMemoryBytes] = " 5",
            [ComponentProperties.PowerLimitWatts] = "450,5 W",
            [ComponentProperties.PciAddress] = "01:00.0",
        });

        Assert.False(component.TryGetUInt64(ComponentProperties.CapacityBytes, out _));
        Assert.False(component.TryGetUInt64(ComponentProperties.LogicalProcessors, out _));
        Assert.False(component.TryGetUInt64(ComponentProperties.PhysicalCores, out _));
        Assert.False(component.TryGetUInt64(ComponentProperties.SharedMemoryBytes, out _));
        Assert.False(component.TryGetUInt64(ComponentProperties.DedicatedMemoryBytes, out _));
        Assert.False(component.TryGetDouble(ComponentProperties.PowerLimitWatts, out _));
        Assert.False(component.TryGetDouble(ComponentProperties.Model, out _));
        Assert.False(component.TryGetPciAddress(out _));
        Assert.False(BuildComponent(null).TryGetPciAddress(out _));
    }

    /// <summary>
    /// Unavailable is NaN, never an invented 0: the helper starts from NaN for a missing key and must not hand out
    /// the 0 that <see cref="double.TryParse(string, out double)"/> leaves behind for malformed text.
    /// </summary>
    [Fact]
    public void Try_get_double_reports_NaN_for_missing_and_malformed_values()
    {
        var component = BuildComponent(new Dictionary<string, string>
        {
            [ComponentProperties.PowerLimitWatts] = "450,5 W",
        });

        Assert.False(component.TryGetDouble(ComponentProperties.Model, out var missing));
        Assert.True(double.IsNaN(missing));
        Assert.False(component.TryGetDouble(ComponentProperties.PowerLimitWatts, out var malformed));
        Assert.True(double.IsNaN(malformed), $"Malformed text read as {malformed}.");
    }

    [Fact]
    public void Properties_merged_from_two_providers_meet_under_the_same_key()
    {
        var gpu = ComponentIds.GpuByPci(new PciAddress(0, 1, 0, 0));
        var vendor = new FakeProvider("nvml", Info(gpu.Value, "utilization"));
        vendor.Components.Add(new ComponentInfo(gpu, ComponentKind.Gpu, "RTX 4090", ComponentIds.System,
            new Dictionary<string, string>
            {
                [ComponentProperties.PciDeviceId] = ComponentProperties.FormatPciId(0x2684),
                [ComponentProperties.Uuid] = "GPU-1234",
            }));
        var generic = new FakeProvider("windows.gpu", Info(gpu.Value, "d3d/utilization"));
        generic.Components.Add(new ComponentInfo(gpu, ComponentKind.Gpu, "NVIDIA GeForce RTX 4090",
            ComponentIds.System, new Dictionary<string, string>
            {
                [ComponentProperties.PciDeviceId] = ComponentProperties.FormatPciId(0x2684),
                [ComponentProperties.PciVendorId] = ComponentProperties.FormatPciId(0x10DE),
            }) { IsReference = true });
        using var sampler = new SensorSampler([vendor, generic], null, new FakeTimeProvider());

        sampler.Initialize();

        Assert.True(sampler.Catalog.TryGetComponent(gpu, out var component));
        Assert.Equal("RTX 4090", component.Name);
        Assert.Equal(3, component.Properties.Count);
        Assert.Equal("2684", component.GetProperty(ComponentProperties.PciDeviceId));
        Assert.Equal("10de", component.GetProperty(ComponentProperties.PciVendorId));
    }

    private static HardwareComponent BuildComponent(Dictionary<string, string>? properties)
    {
        var id = new ComponentId("thing/a");
        var provider = new FakeProvider("p", Info(id.Value, "x"));
        provider.Components.Add(new ComponentInfo(id, ComponentKind.Other, "A", null, properties));
        using var sampler = new SensorSampler([provider], null, new FakeTimeProvider());
        sampler.Initialize();
        Assert.True(sampler.Catalog.TryGetComponent(id, out var component));
        return component;
    }
}
