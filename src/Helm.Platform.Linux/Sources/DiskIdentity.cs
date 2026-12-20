using System.Text;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// The boot-stable key of a whole disk, used in its component id (<c>storage/{key}</c>). Kernel names are not
/// stable: <c>sdX</c> letters follow (asynchronous) probe order and NVMe controller numbers follow PCIe probe order,
/// so <c>nvme0n1</c> can be another drive after a reboot. The disk source and the hwmon provider (NVMe and drivetemp
/// temperatures) both key disks through this class, so their sensors land on one component. Discovery only; allocates.
/// </summary>
internal static class DiskIdentity
{
    /// <summary><c>/sys/block/{kernel name}</c>; sysfs spells '/' in names (<c>cciss/c0d0</c>) as '!'.</summary>
    public static string BlockDirectory(string sysRoot, string kernelName) =>
        Path.Combine(sysRoot, "block", kernelName.Replace('/', '!'));

    /// <summary>
    /// The first persistent identifier the kernel offers, in order: the device-mapper or md UUID for volumes, the
    /// namespace or LUN <c>wwid</c> (NVMe EUI-64/NGUID, SCSI NAA/T10), model plus serial number, and finally the kernel
    /// name when the device reports nothing persistent (virtual disks without a serial).
    /// </summary>
    /// <param name="blockDirectory">The disk's <see cref="BlockDirectory"/>.</param>
    /// <param name="kernelName">Kernel name (<c>nvme0n1</c>, <c>sda</c>, <c>dm-0</c>).</param>
    public static string StableKey(string blockDirectory, string kernelName)
    {
        if (kernelName.StartsWith("dm-", StringComparison.Ordinal))
        {
            return Read(blockDirectory, "dm", "uuid") ?? Read(blockDirectory, "dm", "name") ?? kernelName;
        }

        if (kernelName.StartsWith("md", StringComparison.Ordinal))
        {
            return Read(blockDirectory, "md", "uuid") ?? kernelName;
        }

        if ((Read(blockDirectory, "wwid") ?? Read(blockDirectory, "device", "wwid")) is { } wwid)
        {
            return wwid;
        }

        // virtio-blk has the serial on the disk; NVMe, MMC and some USB bridges on the device.
        if ((Read(blockDirectory, "serial") ?? Read(blockDirectory, "device", "serial")) is { } serial)
        {
            return Read(blockDirectory, "device", "model") is { } model ? model + "-" + serial : serial;
        }

        return kernelName;
    }

    /// <summary>
    /// Reads an attribute, trimmed and with every whitespace run collapsed to one '-' (T10 ids and models are padded
    /// with spaces); null when missing or empty.
    /// </summary>
    private static string? Read(string directory, params ReadOnlySpan<string> parts)
    {
        var path = directory;
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
        }

        var text = SysFile.ReadAllTextOrNull(path);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var result = new StringBuilder(text.Length);
        var inSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                inSpace = true;
                continue;
            }

            if (inSpace && result.Length > 0)
            {
                result.Append('-');
            }

            inSpace = false;
            result.Append(c);
        }

        return result.Length == 0 ? null : result.ToString();
    }
}
