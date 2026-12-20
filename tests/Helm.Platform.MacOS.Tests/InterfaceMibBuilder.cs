using System.Buffers.Binary;
using System.Text;

namespace Helm.Platform.MacOS.Tests;

/// <summary>Builds interface-list sysctl output in either format, for tests that must hold for both.</summary>
internal interface IInterfaceListBuilder
{
    IInterfaceListBuilder Add(string name, byte ifType, ulong receivedBytes, ulong sentBytes, ulong receivedPackets,
        ulong sentPackets, ulong baudrate = 0);

    byte[] ToArray();
}

/// <summary>
/// Builds <c>net.link.generic.ifalldata.*.general</c> output (an array of <c>struct ifmibdata</c>) by hand, with
/// offsets written out from bsd/net/if_mib.h and bsd/net/if_var.h rather than taken from the production struct.
/// </summary>
internal sealed class InterfaceMibBuilder : IInterfaceListBuilder
{
    // char ifmd_name[16]; 5 unsigned ints; unsigned int ifmd_filler[4]; struct if_data64 (pack 4) => 16 + 20 + 16 = 52.
    private const int EntrySize = 180;
    private const int FlagsOffset = 20;
    private const int DataOffset = 52;

    private readonly List<byte> _bytes = [];

    public byte[] ToArray() => [.. _bytes];

    IInterfaceListBuilder IInterfaceListBuilder.Add(string name, byte ifType, ulong receivedBytes, ulong sentBytes,
        ulong receivedPackets, ulong sentPackets, ulong baudrate) =>
        AddInterface(name, ifType, receivedBytes, sentBytes, receivedPackets, sentPackets, baudrate);

    public InterfaceMibBuilder AddInterface(string name, byte ifType, ulong receivedBytes, ulong sentBytes,
        ulong receivedPackets, ulong sentPackets, ulong baudrate = 0)
    {
        var entry = new byte[EntrySize];
        var span = entry.AsSpan();
        Encoding.ASCII.GetBytes(name).CopyTo(span); // NUL-terminated by the zeroed rest of the 16 bytes
        BinaryPrimitives.WriteUInt32LittleEndian(span[FlagsOffset..], 0x8863); // ifmd_flags

        span[DataOffset + 0] = ifType; // ifi_type
        BinaryPrimitives.WriteUInt32LittleEndian(span[(DataOffset + 8)..], 1500); // ifi_mtu
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 16)..], baudrate); // ifi_baudrate
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 24)..], receivedPackets); // ifi_ipackets
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 32)..], 7); // ifi_ierrors (must be ignored)
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 40)..], sentPackets); // ifi_opackets
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 64)..], receivedBytes); // ifi_ibytes
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 72)..], sentBytes); // ifi_obytes
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 80)..], 99); // ifi_imcasts (must be ignored)

        _bytes.AddRange(entry);
        return this;
    }

    /// <summary>The zero-filled entry the kernel writes for an interface that is not fully attached.</summary>
    public InterfaceMibBuilder AddDetached()
    {
        _bytes.AddRange(new byte[EntrySize]);
        return this;
    }

    public InterfaceMibBuilder AddRaw(params byte[] bytes)
    {
        _bytes.AddRange(bytes);
        return this;
    }
}
