using System.Buffers;
using System.Globalization;
using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Providers;

/// <summary>What a hwmon chip measures, which decides the component its sensors attach to.</summary>
internal enum HwmonChipClass : byte
{
    Cpu,
    Gpu,
    Nvme,
    DriveTemp,
    ThermalZone,
    Mainboard,
    Other,
}

internal enum HwmonChannelType : byte
{
    Temperature,
    Fan,
    Voltage,
    Current,
    Power,
    Energy,
    Pwm,
}

/// <summary>One <c>/sys/class/hwmon/hwmonN</c> entry.</summary>
/// <param name="Directory">
/// The <c>hwmonN</c> directory. Its number is not stable across boots: never use it in ids.
/// </param>
/// <param name="Name">Driver-chosen chip name (<c>k10temp</c>, <c>amdgpu</c>, <c>nct6798</c>).</param>
/// <param name="AttributeDirectory">
/// Where the attributes live: the hwmon directory, or <c>device/</c> for old drivers.
/// </param>
/// <param name="DeviceDirectory">
/// The <c>device</c> link (as a path through the link), or null for virtual chips.
/// </param>
/// <param name="DeviceName">
/// Kernel name of the parent device (<c>0000:03:00.0</c>, <c>coretemp.0</c>, <c>nvme0</c>).
/// </param>
/// <param name="Ordinal">Rank among chips of the same name, ordered by device path (stable across boots).</param>
/// <param name="SameNameCount">How many chips share <paramref name="Name"/>.</param>
/// <param name="DevicePath">
/// Canonical path of the parent device (<c>/sys/devices/pci0000:00/0000:00:14.0/i2c-1/1-0051</c>), or null.
/// </param>
internal sealed record HwmonChip(
    string Directory,
    string Name,
    string AttributeDirectory,
    string? DeviceDirectory,
    string? DeviceName,
    int Ordinal,
    int SameNameCount,
    string? DevicePath = null);

/// <summary>Where a chip's sensors go.</summary>
/// <param name="Package">CPU package for <see cref="HwmonChipClass.Cpu"/>.</param>
/// <param name="Gpu">PCI address for <see cref="HwmonChipClass.Gpu"/>.</param>
/// <param name="Key">Component key for thermal zones, mainboard chips and other chips.</param>
/// <param name="Die">
/// For CPU chips, the die within the package (0 for the first). Multi-die packages (Zen 1 Threadripper and EPYC) have
/// one k10temp chip per die; the extra dies' sensors get a die suffix on the same package.
/// </param>
internal readonly record struct HwmonPlacement(HwmonChipClass Class, int Package, PciAddress Gpu, string Key,
    int Die = 0);

/// <summary>An attribute that was readable at discovery, kept open for sampling.</summary>
internal sealed record HwmonAttribute(HwmonChannelType Type, int Index, string? Label, SysFile File);

/// <summary>
/// Finds hwmon chips and their attributes, and decides component placement. Discovery only; allocates.
/// </summary>
internal static class HwmonChips
{
    private static readonly string[] MainboardPrefixes =
        ["nct", "it8", "w83", "f71", "f75", "asus", "atk0110", "dell", "thinkpad", "gigabyte", "sch5", "applesmc"];

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    public static string ClassDirectory(LinuxPlatformOptions options) => Path.Join(options.SysRoot, "class", "hwmon");

    /// <summary>
    /// Disk temperature chips. Every NVMe temperature read is a Get Log Page admin command (the driver does not cache
    /// the SMART log; each channel fetches it again) and drivetemp issues ATA/SCSI commands, so these chips run in
    /// their own, slower provider.
    /// </summary>
    public static bool IsStorage(HwmonChipClass chipClass) =>
        chipClass is HwmonChipClass.Nvme or HwmonChipClass.DriveTemp;

    /// <summary>All chips with a name and at least one attribute, in a boot-independent order.</summary>
    public static List<HwmonChip> Scan(LinuxPlatformOptions options, DeviceLinkResolver resolve)
    {
        var root = ClassDirectory(options);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var found = new List<(string Directory, string Name, string AttributeDirectory, string? DeviceDirectory,
            string? DeviceName, string? DevicePath, string SortKey)>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var deviceLink = Path.Join(directory, "device");
            var deviceDirectory = Directory.Exists(deviceLink) ? deviceLink : null;
            var name = ReadName(directory) ?? (deviceDirectory is null ? null : ReadName(deviceDirectory));
            if (name is null)
            {
                continue;
            }

            string? attributeDirectory = HasAttributes(directory) ? directory
                : deviceDirectory is not null && HasAttributes(deviceDirectory) ? deviceDirectory : null;
            if (attributeDirectory is null)
            {
                continue;
            }

            var devicePath = deviceDirectory is null ? null : resolve(deviceLink);
            var deviceName = devicePath is null ? null : SysfsLinks.LastSegment(devicePath);
            // Device paths are stable across boots; hwmonN numbers are not. Virtual chips have no device, and
            // their directory name is the best order there is.
            found.Add((directory, name, attributeDirectory, deviceDirectory, deviceName, devicePath,
                devicePath ?? "~" + SysfsLinks.LastSegment(directory)));
        }

        found.Sort(static (a, b) =>
        {
            var byName = string.CompareOrdinal(a.Name, b.Name);
            return byName != 0 ? byName : string.CompareOrdinal(a.SortKey, b.SortKey);
        });

        var chips = new List<HwmonChip>(found.Count);
        for (var i = 0; i < found.Count; i++)
        {
            var first = i;
            while (first > 0 && found[first - 1].Name == found[i].Name)
            {
                first--;
            }

            var count = found.Count(f => f.Name == found[i].Name);
            var (directory, name, attributeDirectory, deviceDirectory, deviceName, devicePath, _) = found[i];
            chips.Add(new HwmonChip(directory, name, attributeDirectory, deviceDirectory, deviceName, i - first,
                count, devicePath));
        }

        return chips;
    }

    public static HwmonChipClass Classify(string chipName)
    {
        switch (chipName)
        {
            case "k10temp" or "zenpower" or "coretemp" or "cpu_thermal":
                return HwmonChipClass.Cpu;
            case "amdgpu" or "radeon" or "nouveau" or "i915" or "xe":
                return HwmonChipClass.Gpu;
            case "nvme":
                return HwmonChipClass.Nvme;
            case "drivetemp":
                return HwmonChipClass.DriveTemp;
            case "acpitz":
                return HwmonChipClass.ThermalZone;
        }

        foreach (var prefix in MainboardPrefixes)
        {
            if (chipName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return HwmonChipClass.Mainboard;
            }
        }

        return HwmonChipClass.Other;
    }

    /// <summary>Decides where a chip's sensors go.</summary>
    /// <param name="chip">The chip.</param>
    /// <param name="cpuPackages">CPU packages (sockets) of the machine; 0 when unknown, which counts as one.</param>
    public static HwmonPlacement Place(HwmonChip chip, int cpuPackages = 1)
    {
        var chipClass = Classify(chip.Name);
        switch (chipClass)
        {
            case HwmonChipClass.Cpu:
                // coretemp names its platform device after the package.
                if (chip.Name == "coretemp" && chip.DeviceName is { } platformDevice &&
                    platformDevice.StartsWith("coretemp.", StringComparison.Ordinal) &&
                    int.TryParse(platformDevice.AsSpan("coretemp.".Length), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var number))
                {
                    return new HwmonPlacement(chipClass, number, default, "");
                }

                // k10temp/zenpower bind to the data fabric of every node (00:18.3, 00:19.3, …), so their order by PCI
                // address is the node order, and AMD numbers nodes socket by socket. Zen 1 Threadripper and EPYC have
                // 2-4 nodes (dies) per socket, so the nodes are split evenly over the packages the CPU topology has.
                var packages = Math.Max(1, cpuPackages);
                var package = (int)((long)chip.Ordinal * packages / chip.SameNameCount);
                var firstOfPackage = (int)(((long)package * chip.SameNameCount + packages - 1) / packages);
                return new HwmonPlacement(chipClass, package, default, "", chip.Ordinal - firstOfPackage);
            case HwmonChipClass.Gpu when chip.DeviceName is { } pciDevice &&
                PciAddress.TryParse(pciDevice, out var address):
                return new HwmonPlacement(chipClass, 0, address, "");
            case HwmonChipClass.ThermalZone:
                return new HwmonPlacement(chipClass, 0, default,
                    string.Create(CultureInfo.InvariantCulture, $"{chip.Name}-{chip.Ordinal}"));
            case HwmonChipClass.Mainboard:
                return new HwmonPlacement(chipClass, 0, default,
                    chip.SameNameCount == 1 ? chip.Name : chip.Name + "-" + InstanceKey(chip));
            case HwmonChipClass.Nvme or HwmonChipClass.DriveTemp:
                // Disks are found at declaration time; this key is the fallback when the chip has none.
                return new HwmonPlacement(chipClass, 0, default, chip.Name + "-" + InstanceKey(chip));
            default:
                return new HwmonPlacement(HwmonChipClass.Other, 0, default,
                    chip.SameNameCount == 1 ? chip.Name : chip.Name + "-" + InstanceKey(chip));
        }
    }

    /// <summary>
    /// A boot-stable key that tells chips of the same name apart. Kernel instance numbers are not stable: HID devices
    /// are named <c>bus:vendor:product.N</c> with N a global counter that grows with every plug, I2C bus numbers follow
    /// adapter probe order, and NVMe/SCSI host numbers follow probe order. So the key is, in order: the PCI address;
    /// the USB port path (<c>3-2:1.0</c>); for HID devices elsewhere (Bluetooth) bus, vendor and product without the
    /// counter; for I2C clients the adapter's parent device plus the client address (<c>0000:00:14.0-0051</c>); for
    /// NVMe controllers and SCSI devices their PCI parent; otherwise the device name (platform devices such as
    /// <c>nct6775.656</c> carry their I/O address), or the ordinal for chips without a device. Two chips that still
    /// get the same key are told apart by a suffix in device-path order.
    /// </summary>
    internal static string InstanceKey(HwmonChip chip)
    {
        if (chip.DeviceName is not { } device)
        {
            return chip.Ordinal.ToString(CultureInfo.InvariantCulture);
        }

        string[] segments = chip.DevicePath is { } path ? path.Split('/', StringSplitOptions.RemoveEmptyEntries) : [];
        if (IsI2cClient(device))
        {
            // The adapter's parent (the segment before i2c-N) is the controller: a PCI function, an ACPI device or a
            // USB bridge.
            for (var i = segments.Length - 2; i >= 1; i--)
            {
                if (segments[i].StartsWith("i2c-", StringComparison.Ordinal))
                {
                    return StableName(segments, i - 1, segments[i - 1]) +
                        device[device.IndexOf('-', StringComparison.Ordinal)..];
                }
            }

            return device;
        }

        return StableName(segments, segments.Length - 1, device);
    }

    /// <summary>The boot-stable name of the device <paramref name="name"/> at <paramref name="index"/> of its path.</summary>
    private static string StableName(string[] segments, int index, string name)
    {
        if (PciAddress.TryParse(name, out _))
        {
            return name;
        }

        for (var i = index; i >= 0; i--)
        {
            if (IsUsbPort(segments[i]))
            {
                return segments[i];
            }
        }

        if (IsUsbPort(name))
        {
            return name;
        }

        if (IsHidDevice(name))
        {
            return name[..name.LastIndexOf('.')];
        }

        if (IsProbeOrdered(name))
        {
            for (var i = index; i >= 0; i--)
            {
                if (PciAddress.TryParse(segments[i], out _))
                {
                    return segments[i];
                }
            }
        }

        return name;
    }

    /// <summary>
    /// True for an AMD APU's amdgpu chip: its power1 (labelled PPT) is the whole SoC's socket power, CPU cores
    /// included, not the GPU's. amdgpu hides <c>power1_cap</c> on APUs, while discrete cards have it.
    /// </summary>
    public static bool IsAmdApu(HwmonChip chip, IReadOnlyList<HwmonAttribute> attributes) =>
        chip.Name == "amdgpu" && attributes.Any(static a => a.Type == HwmonChannelType.Power) &&
        !File.Exists(Path.Join(chip.AttributeDirectory, "power1_cap"));

    /// <summary>Block devices served by an NVMe controller (its namespaces), as kernel disk names.</summary>
    public static List<string> NvmeDisks(string controllerDirectory)
    {
        var disks = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in SafeEnumerateDirectories(controllerDirectory))
        {
            if (TryNvmeDiskName(SysfsLinks.LastSegment(entry), out var disk))
            {
                disks.Add(disk);
            }
        }

        return [.. disks];
    }

    /// <summary>
    /// Maps a namespace entry of a controller to its disk: <c>nvme0n1</c> stays, and the multipath path device
    /// <c>nvme{subsystem}c{controller}n{namespace}</c> belongs to the disk <c>nvme{subsystem}n{namespace}</c>.
    /// </summary>
    public static bool TryNvmeDiskName(string entry, out string disk)
    {
        disk = "";
        var text = entry.AsSpan();
        if (!text.StartsWith("nvme") || !TrySkipDigits(ref text, 4, out var subsystem))
        {
            return false;
        }

        if (text.StartsWith("c"))
        {
            if (!TrySkipDigits(ref text, 1, out _))
            {
                return false;
            }
        }

        if (!text.StartsWith("n") || !TrySkipDigits(ref text, 1, out var ns) || !text.IsEmpty)
        {
            return false;
        }

        disk = "nvme" + subsystem + "n" + ns;
        return true;
    }

    /// <summary>Block devices below a SCSI device (drivetemp), as kernel disk names.</summary>
    public static List<string> ScsiDisks(string deviceDirectory) =>
        [.. SafeEnumerateDirectories(Path.Join(deviceDirectory, "block")).Select(SysfsLinks.LastSegment)
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// Opens every attribute that reads successfully now. Disabled, faulted and unreadable ones (for example EIO
    /// from an unplugged probe) are skipped, because the hardware does not have them.
    /// </summary>
    /// <param name="chip">The chip.</param>
    /// <param name="assumeReadable">Open existing attributes without reading them (the device is asleep).</param>
    /// <param name="unreadable">Receives the files that exist but did not read as a number, for diagnostics.</param>
    public static List<HwmonAttribute> OpenAttributes(HwmonChip chip, bool assumeReadable = false,
        List<string>? unreadable = null)
    {
        var candidates = new SortedSet<(HwmonChannelType Type, int Index)>();
        foreach (var file in SafeEnumerateFiles(chip.AttributeDirectory))
        {
            if (TryParseAttributeName(SysfsLinks.LastSegment(file), out var type, out var index))
            {
                candidates.Add((type, index));
            }
        }

        var attributes = new List<HwmonAttribute>();
        try
        {
            foreach (var (type, index) in candidates)
            {
                if (TryOpenAttribute(chip.AttributeDirectory, type, index, assumeReadable, unreadable) is
                    { } attribute)
                {
                    attributes.Add(attribute);
                }
            }
        }
        catch
        {
            foreach (var attribute in attributes)
            {
                attribute.File.Dispose();
            }

            throw;
        }

        return attributes;
    }

    /// <summary>
    /// Parses attribute file names: <c>temp1_input</c>, <c>fan2_input</c>, <c>in0_input</c>, <c>curr1_input</c>,
    /// <c>power1_average</c>, <c>power1_input</c>, <c>energy1_input</c> and <c>pwm1</c>.
    /// </summary>
    public static bool TryParseAttributeName(string fileName, out HwmonChannelType type, out int index)
    {
        index = 0;
        var text = fileName.AsSpan();
        ReadOnlySpan<char> suffix;
        if (TryStrip(ref text, "temp"))
        {
            type = HwmonChannelType.Temperature;
            suffix = "_input";
        }
        else if (TryStrip(ref text, "fan"))
        {
            type = HwmonChannelType.Fan;
            suffix = "_input";
        }
        else if (TryStrip(ref text, "in"))
        {
            type = HwmonChannelType.Voltage;
            suffix = "_input";
        }
        else if (TryStrip(ref text, "curr"))
        {
            type = HwmonChannelType.Current;
            suffix = "_input";
        }
        else if (TryStrip(ref text, "power"))
        {
            type = HwmonChannelType.Power;
            suffix = text.EndsWith("_average") ? "_average" : "_input";
        }
        else if (TryStrip(ref text, "energy"))
        {
            type = HwmonChannelType.Energy;
            suffix = "_input";
        }
        else if (TryStrip(ref text, "pwm"))
        {
            type = HwmonChannelType.Pwm;
            suffix = "";
        }
        else
        {
            type = default;
            return false;
        }

        return text.EndsWith(suffix) && TryParseIndex(text[..^suffix.Length], out index);
    }

    /// <summary>Attribute name prefix in sysfs (<c>temp</c>, <c>in</c>, …).</summary>
    public static string AttributePrefix(HwmonChannelType type) => type switch
    {
        HwmonChannelType.Temperature => "temp",
        HwmonChannelType.Fan => "fan",
        HwmonChannelType.Voltage => "in",
        HwmonChannelType.Current => "curr",
        HwmonChannelType.Power => "power",
        HwmonChannelType.Energy => "energy",
        HwmonChannelType.Pwm => "pwm",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    /// <summary>Factor from the sysfs unit to the canonical unit of the sensor kind.</summary>
    public static double Scale(HwmonChannelType type) => type switch
    {
        HwmonChannelType.Temperature => 1e-3, // millidegree Celsius
        HwmonChannelType.Fan => 1, // RPM
        HwmonChannelType.Voltage => 1e-3, // millivolt
        HwmonChannelType.Current => 1e-3, // milliampere
        HwmonChannelType.Power => 1e-6, // microwatt
        HwmonChannelType.Energy => 1e-6, // microjoule
        HwmonChannelType.Pwm => 100.0 / 255.0, // duty cycle 0-255
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static HwmonAttribute? TryOpenAttribute(string directory, HwmonChannelType type, int index,
        bool assumeReadable, List<string>? unreadable)
    {
        var prefix = AttributePrefix(type) + index.ToString(CultureInfo.InvariantCulture);
        if (type != HwmonChannelType.Pwm && !assumeReadable)
        {
            // pwmN_enable is a control mode, not an on/off switch, so it is not checked for pwm.
            if (ReadInteger(Path.Join(directory, prefix + "_enable")) == 0 ||
                ReadInteger(Path.Join(directory, prefix + "_fault")) is not null and not 0)
            {
                return null;
            }
        }

        // The average is the driver's smoothed value; prefer it over the instantaneous one, as sensors(1) does.
        string[] names = type switch
        {
            HwmonChannelType.Pwm => [prefix],
            HwmonChannelType.Power => [prefix + "_average", prefix + "_input"],
            _ => [prefix + "_input"],
        };

        string? failed = null;
        foreach (var name in names)
        {
            if (SysFile.TryOpen(Path.Join(directory, name), 64) is not { } file)
            {
                continue;
            }

            if (assumeReadable || file.TryReadInt64(out _))
            {
                var label = SysFile.ReadAllTextOrNull(Path.Join(directory, prefix + "_label"));
                return new HwmonAttribute(type, index, string.IsNullOrWhiteSpace(label) ? null : label, file);
            }

            failed ??= name;
            file.Dispose();
        }

        if (failed is not null)
        {
            unreadable?.Add(failed);
        }

        return null;
    }

    private static long? ReadInteger(string path) =>
        long.TryParse(SysFile.ReadAllTextOrNull(path), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;

    /// <summary>A USB device or interface by port path: <c>3-2</c>, <c>1-4.3</c>, <c>3-2:1.0</c>.</summary>
    private static bool IsUsbPort(string segment)
    {
        var text = segment.AsSpan();
        var dash = text.IndexOf('-');
        if (dash <= 0 || !IsDigits(text[..dash]))
        {
            return false;
        }

        var rest = text[(dash + 1)..];
        var colon = rest.IndexOf(':');
        return colon < 0 ? IsDottedDigits(rest) : IsDottedDigits(rest[..colon]) && IsDottedDigits(rest[(colon + 1)..]);
    }

    /// <summary>A HID device: <c>BBBB:VVVV:PPPP.NNNN</c> in hex.</summary>
    private static bool IsHidDevice(string name) =>
        name.Length == 19 && name[4] == ':' && name[9] == ':' && name[14] == '.' &&
        IsHex(name.AsSpan(0, 4)) && IsHex(name.AsSpan(5, 4)) && IsHex(name.AsSpan(10, 4)) && IsHex(name.AsSpan(15, 4));

    /// <summary>An I2C client: <c>{bus}-{address}</c> with the address as 4 hex digits (<c>1-0051</c>).</summary>
    private static bool IsI2cClient(string name)
    {
        var dash = name.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 && IsDigits(name.AsSpan(0, dash)) && name.Length - dash - 1 == 4 &&
            IsHex(name.AsSpan(dash + 1));
    }

    /// <summary>Names numbered in probe order: NVMe controllers (<c>nvme0</c>) and SCSI devices (<c>0:0:0:0</c>).</summary>
    private static bool IsProbeOrdered(string name) =>
        (name.StartsWith("nvme", StringComparison.Ordinal) && IsDigits(name.AsSpan(4))) ||
        (name.Split(':') is { Length: 4 } parts && parts.All(static p => IsDigits(p)));

    private static bool IsDigits(ReadOnlySpan<char> text) => !text.IsEmpty && !text.ContainsAnyExceptInRange('0', '9');

    private static bool IsHex(ReadOnlySpan<char> text) => !text.IsEmpty && !text.ContainsAnyExcept(HexDigits);

    /// <summary>USB port numbers and configuration values: 1-3 digits without a leading zero, separated by dots.</summary>
    private static bool IsDottedDigits(ReadOnlySpan<char> text)
    {
        foreach (var range in text.Split('.'))
        {
            var part = text[range];
            if (!IsDigits(part) || part.Length > 3 || (part.Length > 1 && part[0] == '0'))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ReadName(string directory) =>
        SysFile.ReadAllTextOrNull(Path.Join(directory, "name")) is { Length: > 0 } name ? name : null;

    private static bool HasAttributes(string directory) =>
        SafeEnumerateFiles(directory).Any(static f => TryParseAttributeName(SysfsLinks.LastSegment(f), out _, out _));

    private static string[] SafeEnumerateFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string[] SafeEnumerateDirectories(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.GetDirectories(directory) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool TryStrip(ref ReadOnlySpan<char> text, string prefix)
    {
        if (text.Length > prefix.Length && text.StartsWith(prefix, StringComparison.Ordinal) &&
            char.IsAsciiDigit(text[prefix.Length]))
        {
            text = text[prefix.Length..];
            return true;
        }

        return false;
    }

    private static bool TryParseIndex(ReadOnlySpan<char> digits, out int index)
    {
        index = 0;
        return digits.Length is > 0 and < 6 && !digits.ContainsAnyExceptInRange('0', '9') &&
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    private static bool TrySkipDigits(ref ReadOnlySpan<char> text, int start, out string digits)
    {
        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        digits = text[start..end].ToString();
        text = text[end..];
        return end > start;
    }
}
