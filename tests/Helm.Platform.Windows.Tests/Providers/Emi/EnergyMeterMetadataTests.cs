using System.Buffers.Binary;
using System.Text;
using Helm.Platform.Windows.Providers.Emi;

namespace Helm.Platform.Windows.Tests.Providers.Emi;

public class EnergyMeterMetadataTests
{
    [Fact]
    public void V2_metadata_with_packed_channels_parses()
    {
        // Shape of core 0's meter on the Ryzen 9 9950X3D: 280 bytes, ChannelNameSize = 100, second channel at 174.
        var buffer = V2("Microsoft", "PPM", 1, ("RAPL_Package0_PKG", 100), ("RAPL_Package0_Core0_CORE", 100));
        Assert.Equal(280, buffer.Length);

        Assert.True(EnergyMeterMetadata.TryParse(buffer, 2, out var metadata));

        Assert.Equal("Microsoft", metadata!.Oem);
        Assert.Equal("PPM", metadata.Model);
        Assert.Equal(1, metadata.Revision);
        Assert.Equal(["RAPL_Package0_PKG", "RAPL_Package0_Core0_CORE"], metadata.Channels.Select(static c => c.Name));
        Assert.All(metadata.Channels, static c => Assert.True(c.IsPicowattHours));
    }

    [Fact]
    public void V2_channel_names_of_exact_size_need_no_terminator()
    {
        var buffer = V2("OEM", "Model", 3, ("A", 2), ("SECOND", 12));
        Assert.True(EnergyMeterMetadata.TryParse(buffer, 2, out var metadata));
        Assert.Equal(["A", "SECOND"], metadata!.Channels.Select(static c => c.Name));
    }

    [Fact]
    public void V1_metadata_has_one_channel()
    {
        var buffer = new byte[72 + 20];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, 0);
        WriteString(buffer.AsSpan(4, 32), "Contoso");
        WriteString(buffer.AsSpan(36, 32), "Meter");
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(68), 7);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(70), 20);
        WriteString(buffer.AsSpan(72, 20), "SoC");

        Assert.True(EnergyMeterMetadata.TryParse(buffer, 1, out var metadata));

        Assert.Equal("Contoso", metadata!.Oem);
        Assert.Equal("Meter", metadata.Model);
        Assert.Equal(7, metadata.Revision);
        Assert.Equal("SoC", Assert.Single(metadata.Channels).Name);
    }

    [Fact]
    public void Unknown_unit_is_kept_but_flagged()
    {
        var buffer = V2("OEM", "Model", 1, ("X", 4));
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(68), 5);
        Assert.True(EnergyMeterMetadata.TryParse(buffer, 2, out var metadata));
        Assert.False(Assert.Single(metadata!.Channels).IsPicowattHours);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(67)]
    [InlineData(100)]
    [InlineData(279)]
    public void Truncated_v2_metadata_is_rejected(int length)
    {
        var buffer = V2("Microsoft", "PPM", 1, ("RAPL_Package0_PKG", 100), ("RAPL_Package0_Core0_CORE", 100));
        Assert.False(EnergyMeterMetadata.TryParse(buffer.AsSpan(0, length), 2, out _));
    }

    [Fact]
    public void Truncated_v1_metadata_and_unknown_versions_are_rejected()
    {
        var v1 = new byte[72 + 20];
        BinaryPrimitives.WriteUInt16LittleEndian(v1.AsSpan(70), 20);
        Assert.False(EnergyMeterMetadata.TryParse(v1.AsSpan(0, 80), 1, out _));
        Assert.False(EnergyMeterMetadata.TryParse(v1.AsSpan(0, 71), 1, out _));
        Assert.False(EnergyMeterMetadata.TryParse(v1, 3, out _));
        Assert.False(EnergyMeterMetadata.TryParse(v1, 0, out _));
    }

    [Theory]
    [InlineData("RAPL_Package0_PKG", "Package", 0, 0)]
    [InlineData("RAPL_Package1_PKG", "Package", 1, 0)]
    [InlineData("rapl_package0_pkg", "Package", 0, 0)]
    [InlineData("RAPL_Package0_Core0_CORE", "Core", 0, 0)]
    [InlineData("RAPL_Package0_Core15_CORE", "Core", 0, 15)]
    [InlineData("RAPL_Package1_Core7_CORE", "Core", 1, 7)]
    [InlineData("RAPL_Package0_DRAM", "Other", 0, 0)]
    [InlineData("RAPL_Package0_PSYS", "Other", 0, 0)]
    [InlineData("RAPL_Package_PKG", "Other", 0, 0)]
    [InlineData("RAPL_Package0_Core_CORE", "Other", 0, 0)]
    [InlineData("RAPL_Package0_Core1x_CORE", "Other", 0, 0)]
    [InlineData("RAPL_Package0_Core-1_CORE", "Other", 0, 0)]
    [InlineData("RAPL_Package99999_PKG", "Other", 0, 0)]
    [InlineData("CPU0", "Other", 0, 0)]
    [InlineData("", "Other", 0, 0)]
    public void Channel_names_are_classified(string name, string kind, int package, int core)
    {
        var parsed = EnergyChannelName.Parse(name);
        Assert.Equal(Enum.Parse<EnergyChannelKind>(kind), parsed.Kind);
        Assert.Equal(package, parsed.Package);
        Assert.Equal(core, parsed.Core);
    }

    private static byte[] V2(string oem, string model, ushort revision, params (string Name, int Size)[] channels)
    {
        var length = 68 + channels.Sum(static c => 6 + c.Size);
        var buffer = new byte[length];
        WriteString(buffer.AsSpan(0, 32), oem);
        WriteString(buffer.AsSpan(32, 32), model);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(64), revision);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(66), (ushort)channels.Length);
        var offset = 68;
        foreach (var (name, size) in channels)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 4), (ushort)size);
            WriteString(buffer.AsSpan(offset + 6, size), name);
            offset += 6 + size;
        }

        return buffer;
    }

    private static void WriteString(Span<byte> target, string text) =>
        Encoding.Unicode.GetBytes(text).AsSpan(0, Math.Min(text.Length * 2, target.Length)).CopyTo(target);
}
