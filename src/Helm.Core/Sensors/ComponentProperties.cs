namespace Helm.Core.Sensors;

/// <summary>
/// Well-known keys of <see cref="HardwareComponent.Properties"/> and their value formats. Every backend spells the
/// same fact the same way; consumers read numbers and addresses through the typed helpers on
/// <see cref="HardwareComponent"/>. Backend-specific extra keys are allowed (lower-case, dash-separated).
/// </summary>
public static class ComponentProperties
{
    /// <summary>The OS key the component id was built from (<c>nvme0n1</c>, <c>PhysicalDrive0</c>, an interface GUID).</summary>
    public const string Key = "key";

    /// <summary>Model or marketing name.</summary>
    public const string Model = "model";

    /// <summary>Vendor name ("NVIDIA", "AMD", "AuthenticAMD").</summary>
    public const string Vendor = "vendor";

    /// <summary>Free-text description from the OS (network adapter description).</summary>
    public const string Description = "description";

    /// <summary>Driver name or version.</summary>
    public const string Driver = "driver";

    /// <summary>Serial number, when the OS exposes it without elevation.</summary>
    public const string SerialNumber = "serial";

    /// <summary>Vendor-unique id (NVML UUID).</summary>
    public const string Uuid = "uuid";

    /// <summary>PCI location, formatted with <see cref="PciAddress.ToString"/>.</summary>
    public const string PciAddress = "pci-address";

    /// <summary>PCI vendor id, 4 lower-case hex digits without prefix (<c>10de</c>); see <see cref="FormatPciId"/>.</summary>
    public const string PciVendorId = "pci-vendor-id";

    /// <summary>PCI device id, 4 lower-case hex digits without prefix (<c>2684</c>); see <see cref="FormatPciId"/>.</summary>
    public const string PciDeviceId = "pci-device-id";

    /// <summary>Size in bytes, invariant integer; see <see cref="FormatInteger"/>.</summary>
    public const string CapacityBytes = "capacity-bytes";

    /// <summary>Dedicated (VRAM) memory in bytes, invariant integer.</summary>
    public const string DedicatedMemoryBytes = "dedicated-memory-bytes";

    /// <summary>Shared system memory a GPU may use, in bytes, invariant integer.</summary>
    public const string SharedMemoryBytes = "shared-memory-bytes";

    /// <summary>Power limit in watts, invariant number.</summary>
    public const string PowerLimitWatts = "power-limit-watts";

    /// <summary><see cref="Platform.NetworkInterfaceKind"/> name.</summary>
    public const string InterfaceKind = "interface-kind";

    /// <summary>Logical processor count, invariant integer.</summary>
    public const string LogicalProcessors = "logical-processors";

    /// <summary>Physical core count, invariant integer.</summary>
    public const string PhysicalCores = "physical-cores";

    public static string FormatInteger(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    public static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static string FormatPciId(ushort id) => id.ToString("x4", CultureInfo.InvariantCulture);
}
