using System.Globalization;
using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;
using Helm.Platform.Linux.Sources;

namespace Helm.Platform.Linux.Providers;

/// <summary>
/// Declares the components that Linux providers share with the standard providers (CPU, memory, storage, disks)
/// and with vendor providers (GPUs). All declarations here are references (<see cref="ComponentInfo.IsReference"/>):
/// the standard and vendor providers describe these components better, and their full declarations win regardless
/// of provider order. Discovery only; allocates.
/// </summary>
internal static class SharedComponents
{
    public static void DeclareMemory(ISensorRegistrar registrar) =>
        registrar.AddComponent(new ComponentInfo(ComponentIds.Memory, ComponentKind.Memory, "Memory",
            ComponentIds.System) { IsReference = true });

    public static void DeclareStorage(ISensorRegistrar registrar) =>
        registrar.AddComponent(new ComponentInfo(ComponentIds.Storage, ComponentKind.Storage, "Storage",
            ComponentIds.System) { IsReference = true });

    /// <summary>
    /// A whole disk, keyed exactly as the Linux disk source keys it (<see cref="DiskIdentity.StableKey"/>), so
    /// temperatures merge with the disk's I/O sensors. Named with the kernel name, as the disk source names it.
    /// </summary>
    public static ComponentId DeclareDisk(ISensorRegistrar registrar, string sysRoot, string kernelName,
        string? model)
    {
        DeclareStorage(registrar);
        var key = DiskIdentity.StableKey(DiskIdentity.BlockDirectory(sysRoot, kernelName), kernelName);
        var id = ComponentIds.Disk(key);
        var properties = new Dictionary<string, string> { [ComponentProperties.Key] = key };
        if (!string.IsNullOrEmpty(model))
        {
            properties[ComponentProperties.Model] = model;
        }

        registrar.AddComponent(new ComponentInfo(id, ComponentKind.Disk, kernelName, ComponentIds.Storage,
            properties) { IsReference = true });
        return id;
    }

    public static void DeclareCpu(ISensorRegistrar registrar) =>
        registrar.AddComponent(new ComponentInfo(ComponentIds.Cpu, ComponentKind.Cpu, "CPU", ComponentIds.System)
            { IsReference = true });

    /// <summary>Declares the package and its parent; the CPU source's names replace these.</summary>
    public static ComponentId DeclareCpuPackage(ISensorRegistrar registrar, int package)
    {
        DeclareCpu(registrar);
        var id = ComponentIds.CpuPackage(package);
        registrar.AddComponent(new ComponentInfo(id, ComponentKind.CpuPackage,
            string.Create(CultureInfo.InvariantCulture, $"CPU package {package}"), ComponentIds.Cpu)
            { IsReference = true });
        return id;
    }

    /// <summary>
    /// Declares a GPU from its PCI device directory (reached through a <c>device</c> link). Vendor providers
    /// (NVML) replace this generic name; it only shows for GPUs nobody else describes.
    /// </summary>
    public static ComponentId DeclareGpu(ISensorRegistrar registrar, PciAddress address, string deviceDirectory,
        string driver)
    {
        var id = ComponentIds.GpuByPci(address);
        var vendorId = TryReadPciId(Path.Join(deviceDirectory, "vendor"));
        var deviceId = TryReadPciId(Path.Join(deviceDirectory, "device"));
        var vendor = vendorId is { } known ? VendorName(known) : null;
        var properties = new Dictionary<string, string>
        {
            [ComponentProperties.PciAddress] = address.ToString(),
            [ComponentProperties.Driver] = driver,
        };
        if (vendor is not null)
        {
            properties[ComponentProperties.Vendor] = vendor;
        }

        if (vendorId is { } vendorValue)
        {
            properties[ComponentProperties.PciVendorId] = ComponentProperties.FormatPciId(vendorValue);
        }

        if (deviceId is { } deviceValue)
        {
            properties[ComponentProperties.PciDeviceId] = ComponentProperties.FormatPciId(deviceValue);
        }

        registrar.AddComponent(new ComponentInfo(id, ComponentKind.Gpu, vendor is null ? "GPU" : vendor + " GPU",
            ComponentIds.System, properties) { IsReference = true });
        return id;
    }

    /// <summary>Parses a sysfs PCI id attribute (<c>0x1002</c>), or null when missing or malformed.</summary>
    internal static ushort? TryReadPciId(string path)
    {
        var text = SysFile.ReadAllTextOrNull(path).AsSpan();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return text.Length is > 0 and <= 4 &&
            ushort.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }

    private static string? VendorName(ushort pciVendorId) => pciVendorId switch
    {
        0x1002 => "AMD",
        0x10de => "NVIDIA",
        0x8086 => "Intel",
        _ => null,
    };
}
