using System.Buffers.Binary;
using System.Text;

namespace Helm.Platform.MacOS.Tests;

/// <summary>
/// Builds NET_RT_IFLIST2 sysctl output by hand, with offsets written out from the headers rather than taken from the
/// production structs, so a layout mistake there fails the parser tests.
/// </summary>
internal sealed class RouteMessageBuilder : IInterfaceListBuilder
{
    // bsd/net/if.h if_msghdr2: header 32 bytes, then if_data64 (128 bytes) => 160.
    private const int HeaderSize = 160;
    private const int DataOffset = 32;
    private const byte RtmIfInfo2 = 0x12;
    private const byte RtmNewAddr = 0x0c;
    private const int RtaIfp = 0x10;
    private const byte AfLink = 18;

    private readonly List<byte> _bytes = [];

    public byte[] ToArray() => [.. _bytes];

    IInterfaceListBuilder IInterfaceListBuilder.Add(string name, byte ifType, ulong receivedBytes, ulong sentBytes,
        ulong receivedPackets, ulong sentPackets, ulong baudrate) =>
        AddInterface(name, ifType, receivedBytes, sentBytes, receivedPackets, sentPackets, baudrate: baudrate);

    public RouteMessageBuilder AddInterface(string name, byte ifType, ulong receivedBytes, ulong sentBytes,
        ulong receivedPackets, ulong sentPackets, ushort index = 1, ulong baudrate = 0, int addresses = RtaIfp,
        byte family = AfLink)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var linkAddressLength = 6;

        // sockaddr_dl: 8 fixed bytes + name + link address, at least sizeof(struct sockaddr_dl) = 20.
        var sdlLength = Math.Max(20, 8 + nameBytes.Length + linkAddressLength);
        var length = HeaderSize + RoundUp4(sdlLength);
        var message = new byte[length];
        var span = message.AsSpan();

        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)length); // ifm_msglen
        span[2] = 5; // ifm_version = RTM_VERSION
        span[3] = RtmIfInfo2; // ifm_type
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], addresses); // ifm_addrs
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], 0x8863); // ifm_flags: UP|BROADCAST|RUNNING|...
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], index); // ifm_index
        BinaryPrimitives.WriteInt32LittleEndian(span[20..], 128); // ifm_snd_maxlen

        span[DataOffset + 0] = ifType; // ifi_type
        BinaryPrimitives.WriteUInt32LittleEndian(span[(DataOffset + 8)..], 1500); // ifi_mtu
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 16)..], baudrate); // ifi_baudrate
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 24)..], receivedPackets); // ifi_ipackets
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 32)..], 7); // ifi_ierrors (must be ignored)
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 40)..], sentPackets); // ifi_opackets
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 64)..], receivedBytes); // ifi_ibytes
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 72)..], sentBytes); // ifi_obytes
        BinaryPrimitives.WriteUInt64LittleEndian(span[(DataOffset + 80)..], 99); // ifi_imcasts (must be ignored)

        var sdl = span[HeaderSize..];
        sdl[0] = (byte)sdlLength; // sdl_len
        sdl[1] = family; // sdl_family
        BinaryPrimitives.WriteUInt16LittleEndian(sdl[2..], index); // sdl_index
        sdl[4] = ifType; // sdl_type
        sdl[5] = (byte)nameBytes.Length; // sdl_nlen
        sdl[6] = (byte)linkAddressLength; // sdl_alen
        nameBytes.CopyTo(sdl[8..]);
        for (var i = 0; i < linkAddressLength; i++)
        {
            sdl[8 + nameBytes.Length + i] = (byte)(0xA0 + i);
        }

        _bytes.AddRange(message);
        return this;
    }

    /// <summary>An RTM_NEWADDR message (ifa_msghdr, 20 bytes + one sockaddr_in), which the reader must skip.</summary>
    public RouteMessageBuilder AddAddressMessage()
    {
        var message = new byte[20 + 16];
        BinaryPrimitives.WriteUInt16LittleEndian(message, (ushort)message.Length);
        message[2] = 5;
        message[3] = RtmNewAddr;
        message[20] = 16; // sin_len
        message[21] = 2; // AF_INET
        _bytes.AddRange(message);
        return this;
    }

    public RouteMessageBuilder AddRaw(params byte[] bytes)
    {
        _bytes.AddRange(bytes);
        return this;
    }

    private static int RoundUp4(int value) => (value + 3) & ~3;
}
