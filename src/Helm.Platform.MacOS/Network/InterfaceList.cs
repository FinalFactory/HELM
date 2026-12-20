using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Network;

/// <summary>Which sysctl output an <see cref="InterfaceTable"/> parses.</summary>
internal enum InterfaceListFormat : byte
{
    /// <summary>
    /// <c>net.link.generic.ifalldata.*.general</c> (bsd/net/if_mib.c, <c>IFMIB_IFALLDATA</c>/<c>IFDATA_GENERAL</c>):
    /// one <c>struct ifmibdata</c> per interface with the kernel's 64-bit counters, unrounded, for any process.
    /// </summary>
    InterfaceMib,

    /// <summary>
    /// <c>NET_RT_IFLIST2</c> routing messages. For processes that are not platform binaries, xnu rounds
    /// <c>ifi_ibytes</c>/<c>ifi_obytes</c> down to 1 KiB and, since macOS 13, truncates them to 32 bits
    /// (bsd/net/rtsock.c <c>ALIGN_BYTES</c>), so byte counters wrap at 4 GiB and move in 1 KiB steps; packet counters
    /// are untouched. Used only when the interface MIB is unavailable.
    /// </summary>
    RouteMessages,
}

/// <summary>
/// One interface from either sysctl format. <see cref="Name"/> points into the sysctl buffer.
/// </summary>
internal readonly ref struct InterfaceRecord
{
    public InterfaceRecord(ReadOnlySpan<byte> name, scoped in IfData64 data)
    {
        Name = name;
        Type = data.Type;
        Counters = new NetworkCounters
        {
            ReceivedBytes = data.InputBytes,
            SentBytes = data.OutputBytes,
            ReceivedPackets = data.InputPackets,
            SentPackets = data.OutputPackets,
            LinkSpeedBitsPerSecond = InterfaceLinkSpeed.FromBaudrate(data.Baudrate),
        };
    }

    /// <summary>BSD name (<c>en0</c>) as ASCII bytes.</summary>
    public ReadOnlySpan<byte> Name { get; }

    /// <summary><c>ifi_type</c> (bsd/net/if_types.h).</summary>
    public byte Type { get; }

    /// <summary>Raw counters as the kernel reported them (byte counters not yet widened).</summary>
    public NetworkCounters Counters { get; }
}

/// <summary>Link speed from <c>ifi_baudrate</c>. Pure.</summary>
internal static class InterfaceLinkSpeed
{
    /// <summary>
    /// Bits per second, or 0 when unknown. xnu keeps <c>if_baudrate</c> in 32 bits (bsd/net/kpi_interface.c, "Pin
    /// if_baudrate to 32 bits"): any link faster than 4.29 Gbit/s (10 GbE, Thunderbolt) reads exactly
    /// <see cref="uint.MaxValue"/>, which says "at least 4.29 Gbit/s", not a speed, so it is reported as unknown.
    /// The value is the driver's maximum link bandwidth and is re-read on every sample (Wi-Fi rates change).
    /// </summary>
    public static ulong FromBaudrate(ulong baudrate) => baudrate >= uint.MaxValue ? 0 : baudrate;
}

/// <summary>
/// Walks the <c>net.link.generic.ifalldata</c> output: an array of <c>struct ifmibdata</c> (<see cref="IfMibData"/>).
/// Interfaces that are not fully attached are zero-filled entries with an empty name and are skipped.
/// Allocation-free.
/// </summary>
internal ref struct InterfaceMibReader
{
    private static readonly int EntrySize = Unsafe.SizeOf<IfMibData>();

    private ReadOnlySpan<byte> _remaining;

    public InterfaceMibReader(ReadOnlySpan<byte> buffer) => _remaining = buffer;

    public bool TryReadNext(out InterfaceRecord record)
    {
        while (_remaining.Length >= EntrySize)
        {
            var entry = _remaining[..EntrySize];
            _remaining = _remaining[EntrySize..];

            var nameField = entry[..IfMibData.NameSize];
            var end = nameField.IndexOf((byte)0);
            var name = end < 0 ? nameField : nameField[..end];
            if (name.IsEmpty)
            {
                continue;
            }

            var header = MemoryMarshal.Read<IfMibData>(entry);
            record = new InterfaceRecord(name, header.Data);
            return true;
        }

        // A trailing partial entry would be a layout mismatch: ignore it rather than read garbage.
        _remaining = default;
        record = default;
        return false;
    }
}

/// <summary>Reads either format with one API.</summary>
internal ref struct InterfaceListReader
{
    private readonly InterfaceListFormat _format;
    private InterfaceMibReader _mib;
    private RouteMessageReader _routes;

    public InterfaceListReader(InterfaceListFormat format, ReadOnlySpan<byte> buffer)
    {
        _format = format;
        _mib = format == InterfaceListFormat.InterfaceMib ? new InterfaceMibReader(buffer) : default;
        _routes = format == InterfaceListFormat.RouteMessages ? new RouteMessageReader(buffer) : default;
    }

    public bool TryReadNext(out InterfaceRecord record) => _format == InterfaceListFormat.InterfaceMib
        ? _mib.TryReadNext(out record)
        : _routes.TryReadNext(out record);
}

/// <summary>
/// Walks the <c>sysctl {CTL_NET, PF_ROUTE, 0, 0, NET_RT_IFLIST2, 0}</c> output: a sequence of routing messages,
/// each starting with <c>u_short msglen; u_char version; u_char type</c>. <c>RTM_IFINFO2</c> messages
/// (<see cref="IfMsgHeader2"/>) are returned; address messages in between (<c>RTM_NEWADDR</c>,
/// <c>RTM_NEWMADDR2</c>) are skipped by their length. Allocation-free.
/// </summary>
internal ref struct RouteMessageReader
{
    private static readonly int HeaderSize = Unsafe.SizeOf<IfMsgHeader2>();
    private static readonly int SockaddrDlHeaderSize = Unsafe.SizeOf<SockaddrDlHeader>();

    private ReadOnlySpan<byte> _remaining;

    public RouteMessageReader(ReadOnlySpan<byte> buffer) => _remaining = buffer;

    /// <summary>Returns the next interface, or false at the end of the buffer or at a malformed message.</summary>
    public bool TryReadNext(out InterfaceRecord record)
    {
        while (_remaining.Length >= 4)
        {
            int length = MemoryMarshal.Read<ushort>(_remaining);
            if (length < 4 || length > _remaining.Length)
            {
                // A truncated or corrupt message: everything after it is unreliable.
                _remaining = default;
                break;
            }

            var message = _remaining[..length];
            _remaining = _remaining[length..];
            if (message[3] == RouteConstants.RtmIfInfo2 && TryParseInterface(message, out record))
            {
                return true;
            }
        }

        record = default;
        return false;
    }

    private static bool TryParseInterface(ReadOnlySpan<byte> message, out InterfaceRecord record)
    {
        record = default;
        if (message.Length < HeaderSize + SockaddrDlHeaderSize)
        {
            return false;
        }

        var header = MemoryMarshal.Read<IfMsgHeader2>(message);
        if ((header.Addresses & RouteConstants.RtaIfp) == 0)
        {
            return false;
        }

        // RTA_IFP is the lowest address bit present in an RTM_IFINFO2 message, so its sockaddr_dl comes first.
        var addresses = message[HeaderSize..];
        var link = MemoryMarshal.Read<SockaddrDlHeader>(addresses);
        if (link.Family != RouteConstants.AfLink || link.NameLength == 0 || link.Length > addresses.Length ||
            SockaddrDlHeaderSize + link.NameLength > Math.Min((int)link.Length, addresses.Length))
        {
            return false;
        }

        record = new InterfaceRecord(addresses.Slice(SockaddrDlHeaderSize, link.NameLength), header.Data);
        return true;
    }
}

/// <summary>Display details of an interface that the routing messages do not carry.</summary>
/// <param name="DisplayName">User-facing name ("Wi-Fi", "Thunderbolt Bridge").</param>
/// <param name="IsWireless">True for IEEE 802.11 interfaces, which report <c>IFT_ETHER</c> like wired ones.</param>
internal readonly record struct InterfaceDescription(string? DisplayName, bool IsWireless);

/// <summary>
/// The current interface set and its counters. Matches the names in each sysctl buffer against the cached set
/// without allocating; a different set rebuilds the list and reports <see cref="DeviceReadStatus.Changed"/>.
/// Pure (no OS calls), so it is tested on any OS with hand-built buffers.
/// </summary>
/// <remarks>
/// With <see cref="InterfaceListFormat.RouteMessages"/> the byte counters are taken as 32-bit and widened with
/// <see cref="WrappingCounter"/> (at most one wrap per read, so up to about 34 Gbit/s at 1 s ticks), keyed by
/// interface name so a rebuild does not reset the interfaces that stayed. Their 1 KiB granularity remains.
/// </remarks>
internal sealed class InterfaceTable
{
    /// <summary>Width of the byte counters <see cref="InterfaceListFormat.RouteMessages"/> delivers.</summary>
    private const int RouteMessageByteBits = 32;

    private readonly InterfaceListFormat _format;
    private readonly Func<IReadOnlyDictionary<string, InterfaceDescription>>? _loadDescriptions;
    private byte[][] _names = [];
    private bool[] _seen = [];
    private WrappingCounter[] _received = [];
    private WrappingCounter[] _sent = [];

    /// <param name="format">The sysctl output <see cref="Update"/> and <see cref="Rebuild"/> parse.</param>
    /// <param name="loadDescriptions">
    /// Optional source of display names keyed by BSD name; called once per rebuild, never per tick.
    /// </param>
    public InterfaceTable(InterfaceListFormat format,
        Func<IReadOnlyDictionary<string, InterfaceDescription>>? loadDescriptions = null)
    {
        _format = format;
        _loadDescriptions = loadDescriptions;
    }

    public InterfaceListFormat Format => _format;

    public IReadOnlyList<NetworkInterfaceInfo> Interfaces { get; private set; } = [];

    /// <summary>
    /// Writes the counters of every known interface, in <see cref="Interfaces"/> order, or rebuilds the list from
    /// <paramref name="buffer"/> and returns <see cref="DeviceReadStatus.Changed"/> if the set of names differs.
    /// </summary>
    public DeviceReadStatus Update(ReadOnlySpan<byte> buffer, Span<NetworkCounters> counters)
    {
        if (counters.Length < _names.Length)
        {
            return DeviceReadStatus.Failed;
        }

        _seen.AsSpan().Clear();
        var found = 0;
        var position = 0;
        var reader = new InterfaceListReader(_format, buffer);
        while (reader.TryReadNext(out var record))
        {
            var index = Find(record.Name, position);
            if (index < 0)
            {
                Rebuild(buffer);
                return DeviceReadStatus.Changed;
            }

            if (_seen[index])
            {
                continue; // Duplicate entry: Rebuild keeps the first one, so do the same here.
            }

            _seen[index] = true;
            counters[index] = record.Counters;
            if (_format == InterfaceListFormat.RouteMessages)
            {
                // Widening only tracks the raw counter, so doing it before a set change is detected loses nothing.
                counters[index].ReceivedBytes = _received[index].Extend(record.Counters.ReceivedBytes,
                    RouteMessageByteBits);
                counters[index].SentBytes = _sent[index].Extend(record.Counters.SentBytes, RouteMessageByteBits);
            }

            found++;
            position = index + 1;
        }

        if (found != _names.Length)
        {
            Rebuild(buffer);
            return DeviceReadStatus.Changed;
        }

        return DeviceReadStatus.Ok;
    }

    /// <summary>Replaces the set with the interfaces in <paramref name="buffer"/>. Allocates.</summary>
    public void Rebuild(ReadOnlySpan<byte> buffer)
    {
        var names = new List<byte[]>();
        var interfaces = new List<NetworkInterfaceInfo>();
        var descriptions = _loadDescriptions?.Invoke();
        var reader = new InterfaceListReader(_format, buffer);
        while (reader.TryReadNext(out var record))
        {
            if (IndexOf(names, record.Name) >= 0)
            {
                continue; // The kernel lists each interface once; tolerate a duplicate rather than fail.
            }

            names.Add(record.Name.ToArray());
            interfaces.Add(Describe(record, descriptions));
        }

        // Wrap state follows the interface, not its position.
        var received = new WrappingCounter[names.Count];
        var sent = new WrappingCounter[names.Count];
        for (var i = 0; i < _names.Length; i++)
        {
            var index = IndexOf(names, _names[i]);
            if (index >= 0)
            {
                received[index] = _received[i];
                sent[index] = _sent[i];
            }
        }

        _names = [.. names];
        _seen = new bool[_names.Length];
        _received = received;
        _sent = sent;
        Interfaces = interfaces.AsReadOnly();
    }

    private static int IndexOf(List<byte[]> names, ReadOnlySpan<byte> name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (name.SequenceEqual(names[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private int Find(ReadOnlySpan<byte> name, int expected)
    {
        // The kernel lists interfaces in index order, so the next cached position is almost always right.
        if (expected < _names.Length && name.SequenceEqual(_names[expected]))
        {
            return expected;
        }

        for (var i = 0; i < _names.Length; i++)
        {
            if (name.SequenceEqual(_names[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static NetworkInterfaceInfo Describe(in InterfaceRecord record,
        IReadOnlyDictionary<string, InterfaceDescription>? descriptions)
    {
        var key = System.Text.Encoding.ASCII.GetString(record.Name);
        var description = descriptions?.GetValueOrDefault(key) ?? default;
        var kind = InterfaceClassifier.Classify(record.Name, record.Type, description.IsWireless);
        var name = description.DisplayName is { Length: > 0 } displayName ? $"{displayName} ({key})" : key;
        var speed = record.Counters.LinkSpeedBitsPerSecond;
        return new NetworkInterfaceInfo(key, name, description.DisplayName, kind, speed > 0 ? speed : null,
            InterfaceClassifier.CountsTowardTotal(kind));
    }
}

/// <summary>Interface kind from <c>ifi_type</c> and the BSD name. Pure.</summary>
internal static class InterfaceClassifier
{
    // bsd/net/if_types.h
    private const byte IftEther = 0x06;
    private const byte IftPpp = 0x17;
    private const byte IftLoop = 0x18;
    private const byte IftGif = 0x37;
    private const byte IftStf = 0x39;
    private const byte IftIeee80211 = 0x47;
    private const byte IftL2Vlan = 0x87;
    private const byte IftBridge = 0xd1;
    private const byte IftCellular = 0xff;

    /// <summary>
    /// Kind of an interface. Name prefixes win over <c>ifi_type</c> because Apple's virtual interfaces mostly report
    /// <c>IFT_ETHER</c> or <c>IFT_OTHER</c>: <c>utun</c>/<c>ipsec</c>/<c>gif</c>/<c>stf</c>/<c>ppp</c> are tunnels;
    /// <c>bridge</c>, <c>awdl</c> (AirDrop), <c>llw</c> (low-latency WLAN), <c>anpi</c> (Apple Silicon internal),
    /// <c>ap</c> (Personal Hotspot access point), <c>vmenet</c> (Virtualization.framework) and <c>feth</c> are
    /// virtual. Wi-Fi also reports <c>IFT_ETHER</c>, so <paramref name="isWireless"/> comes from SystemConfiguration.
    /// </summary>
    public static NetworkInterfaceKind Classify(ReadOnlySpan<byte> name, byte ifType, bool isWireless)
    {
        if (ifType == IftLoop || HasUnitPrefix(name, "lo"u8))
        {
            return NetworkInterfaceKind.Loopback;
        }

        if (HasUnitPrefix(name, "utun"u8) || HasUnitPrefix(name, "ipsec"u8) || HasUnitPrefix(name, "gif"u8) ||
            HasUnitPrefix(name, "stf"u8) || HasUnitPrefix(name, "ppp"u8) ||
            ifType is IftGif or IftStf or IftPpp)
        {
            return NetworkInterfaceKind.Tunnel;
        }

        if (HasUnitPrefix(name, "bridge"u8) || HasUnitPrefix(name, "awdl"u8) || HasUnitPrefix(name, "llw"u8) ||
            HasUnitPrefix(name, "anpi"u8) || HasUnitPrefix(name, "ap"u8) || HasUnitPrefix(name, "vmenet"u8) ||
            HasUnitPrefix(name, "feth"u8) || ifType is IftBridge or IftL2Vlan)
        {
            return NetworkInterfaceKind.Virtual;
        }

        if (ifType == IftCellular || HasUnitPrefix(name, "pdp_ip"u8))
        {
            return NetworkInterfaceKind.Cellular;
        }

        if (isWireless || ifType == IftIeee80211)
        {
            return NetworkInterfaceKind.Wireless;
        }

        return ifType == IftEther ? NetworkInterfaceKind.Ethernet : NetworkInterfaceKind.Other;
    }

    /// <summary>Only physical links count: their traffic is not already included in another interface.</summary>
    public static bool CountsTowardTotal(NetworkInterfaceKind kind) =>
        kind is NetworkInterfaceKind.Ethernet or NetworkInterfaceKind.Wireless or NetworkInterfaceKind.Cellular;

    /// <summary>
    /// <paramref name="name"/> is <paramref name="prefix"/> followed by a unit number (<c>ap1</c>, not <c>apple</c>).
    /// </summary>
    private static bool HasUnitPrefix(ReadOnlySpan<byte> name, ReadOnlySpan<byte> prefix)
    {
        if (name.Length <= prefix.Length || !name.StartsWith(prefix))
        {
            return false;
        }

        foreach (var c in name[prefix.Length..])
        {
            if (c is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        return true;
    }
}
