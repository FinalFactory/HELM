using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers.Emi;

/// <summary>One channel of an energy meter, in the order of its measurements.</summary>
/// <param name="Name">Channel name, for example <c>RAPL_Package0_PKG</c>.</param>
/// <param name="Unit">The <c>EMI_MEASUREMENT_UNIT</c>; only picowatt-hours is defined.</param>
internal readonly record struct EnergyMeterChannel(string Name, int Unit)
{
    public bool IsPicowattHours => Unit == EmiMeasurementUnitPicowattHours;
}

/// <summary>An energy meter's description, from <c>IOCTL_EMI_GET_METADATA</c>.</summary>
internal sealed record EnergyMeterMetadata(string Oem, string Model, ushort Revision,
    IReadOnlyList<EnergyMeterChannel> Channels)
{
    // EMI_METADATA_V1: MeasurementUnit, HardwareOEM[16], HardwareModel[16], HardwareRevision, MeteredHardwareNameSize,
    // MeteredHardwareName[].
    private const int V1OemOffset = 4;
    private const int V1ModelOffset = V1OemOffset + (EmiNameMax * sizeof(char));
    private const int V1RevisionOffset = V1ModelOffset + (EmiNameMax * sizeof(char));
    private const int V1NameSizeOffset = V1RevisionOffset + sizeof(ushort);
    private const int V1NameOffset = V1NameSizeOffset + sizeof(ushort);

    // EMI_METADATA_V2: HardwareOEM[16], HardwareModel[16], HardwareRevision, ChannelCount, Channels[].
    private const int V2ModelOffset = EmiNameMax * sizeof(char);
    private const int V2RevisionOffset = V2ModelOffset + (EmiNameMax * sizeof(char));
    private const int V2CountOffset = V2RevisionOffset + sizeof(ushort);
    private const int V2ChannelsOffset = V2CountOffset + sizeof(ushort);

    // EMI_CHANNEL_V2: MeasurementUnit, ChannelNameSize (bytes), ChannelName[]. FIELD_OFFSET(ChannelName) = 6, and
    // EMI_CHANNEL_V2_NEXT_CHANNEL advances by 6 + ChannelNameSize, so entries are packed and may be unaligned.
    private const int ChannelNameSizeOffset = 4;
    private const int ChannelNameOffset = 6;

    /// <summary>
    /// Parses the metadata of an EMI v1 or v2 meter. Reads every field by byte offset (little-endian, unaligned), so a
    /// short or corrupt buffer is rejected instead of read past.
    /// </summary>
    /// <returns>False for an unknown version or a malformed buffer.</returns>
    public static bool TryParse(ReadOnlySpan<byte> metadata, ushort version, out EnergyMeterMetadata? result)
    {
        result = null;
        return version switch
        {
            EmiVersionV1 => TryParseV1(metadata, out result),
            EmiVersionV2 => TryParseV2(metadata, out result),
            _ => false,
        };
    }

    private static bool TryParseV1(ReadOnlySpan<byte> metadata, out EnergyMeterMetadata? result)
    {
        result = null;
        if (metadata.Length < V1NameOffset)
        {
            return false;
        }

        var unit = BinaryPrimitives.ReadInt32LittleEndian(metadata);
        var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(metadata[V1NameSizeOffset..]);
        if (V1NameOffset + nameSize > metadata.Length)
        {
            return false;
        }

        var name = ReadString(metadata.Slice(V1NameOffset, nameSize));
        result = new EnergyMeterMetadata(ReadString(metadata.Slice(V1OemOffset, EmiNameMax * sizeof(char))),
            ReadString(metadata.Slice(V1ModelOffset, EmiNameMax * sizeof(char))),
            BinaryPrimitives.ReadUInt16LittleEndian(metadata[V1RevisionOffset..]),
            [new EnergyMeterChannel(name, unit)]);
        return true;
    }

    private static bool TryParseV2(ReadOnlySpan<byte> metadata, out EnergyMeterMetadata? result)
    {
        result = null;
        if (metadata.Length < V2ChannelsOffset)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(metadata[V2CountOffset..]);
        var channels = new EnergyMeterChannel[count];
        var offset = V2ChannelsOffset;
        for (var i = 0; i < count; i++)
        {
            if (offset + ChannelNameOffset > metadata.Length)
            {
                return false;
            }

            var entry = metadata[offset..];
            var unit = BinaryPrimitives.ReadInt32LittleEndian(entry);
            var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(entry[ChannelNameSizeOffset..]);
            if (ChannelNameOffset + nameSize > entry.Length)
            {
                return false;
            }

            channels[i] = new EnergyMeterChannel(ReadString(entry.Slice(ChannelNameOffset, nameSize)), unit);
            offset += ChannelNameOffset + nameSize;
        }

        result = new EnergyMeterMetadata(ReadString(metadata[..V2ModelOffset]),
            ReadString(metadata.Slice(V2ModelOffset, EmiNameMax * sizeof(char))),
            BinaryPrimitives.ReadUInt16LittleEndian(metadata[V2RevisionOffset..]), channels);
        return true;
    }

    /// <summary>A UTF-16 name up to its terminator (names are fixed-size buffers padded with zeros), trimmed.</summary>
    private static string ReadString(ReadOnlySpan<byte> bytes)
    {
        // Byte offsets may be odd-aligned for chars; copy instead of reinterpreting in place. Discovery only, and the
        // length comes from the driver, so a heap buffer rather than stackalloc.
        Span<char> text = new char[bytes.Length / sizeof(char)];
        bytes[..(text.Length * sizeof(char))].CopyTo(MemoryMarshal.AsBytes(text));
        var end = text.IndexOf('\0');
        return (end < 0 ? text : text[..end]).Trim().ToString();
    }
}

/// <summary>What an EMI channel meters, from its name.</summary>
internal enum EnergyChannelKind : byte
{
    /// <summary>Anything else (DRAM, platform, SoC meters, vendor names).</summary>
    Other,

    /// <summary><c>RAPL_Package{n}_PKG</c>: a whole CPU package.</summary>
    Package,

    /// <summary><c>RAPL_Package{n}_Core{k}_CORE</c>: one physical core.</summary>
    Core,
}

/// <summary>A classified EMI channel name.</summary>
/// <param name="Kind">What it meters.</param>
/// <param name="Package">CPU package index for <see cref="EnergyChannelKind.Package"/> and <see cref="EnergyChannelKind.Core"/>.</param>
/// <param name="Core">Physical core index within the package for <see cref="EnergyChannelKind.Core"/>.</param>
internal readonly record struct EnergyChannelName(EnergyChannelKind Kind, int Package, int Core)
{
    private const string Rapl = "RAPL_Package";
    private const string PackageSuffix = "_PKG";
    private const string CoreInfix = "_Core";
    private const string CoreSuffix = "_CORE";

    /// <summary>
    /// Classifies the RAPL names of the in-box processor power management driver (verified on AMD Zen 5:
    /// <c>RAPL_Package0_PKG</c>, <c>RAPL_Package0_Core0_CORE</c>…). Everything else is <see cref="EnergyChannelKind.Other"/>.
    /// </summary>
    public static EnergyChannelName Parse(ReadOnlySpan<char> name)
    {
        if (!name.StartsWith(Rapl, StringComparison.OrdinalIgnoreCase))
        {
            return default;
        }

        var rest = name[Rapl.Length..];
        var digits = CountDigits(rest);
        if (digits == 0 || !TryParseIndex(rest[..digits], out var package))
        {
            return default;
        }

        rest = rest[digits..];
        if (rest.Equals(PackageSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return new EnergyChannelName(EnergyChannelKind.Package, package, 0);
        }

        if (!rest.StartsWith(CoreInfix, StringComparison.OrdinalIgnoreCase) ||
            !rest.EndsWith(CoreSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return default;
        }

        var coreText = rest[CoreInfix.Length..^CoreSuffix.Length];
        return coreText.Length > 0 && CountDigits(coreText) == coreText.Length && TryParseIndex(coreText, out var core)
            ? new EnergyChannelName(EnergyChannelKind.Core, package, core)
            : default;
    }

    private static int CountDigits(ReadOnlySpan<char> text)
    {
        var count = 0;
        while (count < text.Length && char.IsAsciiDigit(text[count]))
        {
            count++;
        }

        return count;
    }

    private static bool TryParseIndex(ReadOnlySpan<char> digits, out int value) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value < 4096;
}
