using System.Diagnostics;
using System.Globalization;
using Helm.Core.Platform;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// Interface counters from <c>/proc/net/dev</c> (64-bit on every current kernel), with kind and link speed from
/// <c>/sys/class/net/&lt;if&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// Interfaces backed by a device (<c>/sys/class/net/&lt;if&gt;/device</c>) count toward the totals; bridges, veth
/// pairs, bonds, VLANs and tunnels do not, since their traffic also passes a physical interface. Inside a container
/// or some VMs no interface has a device; then every non-loopback interface counts, because the container's veth
/// is the only path out and there is no physical interface the traffic could be counted twice on.
/// </para>
/// <para>Like disks, an added or removed interface is detected in place and answered with
/// <see cref="DeviceReadStatus.Changed"/>.</para>
/// <para>
/// The current link speed (<see cref="NetworkCounterFields.LinkSpeed"/>) comes from <c>/sys/class/net/&lt;if&gt;/speed</c>,
/// re-read every <see cref="LinkSpeedRefreshInterval"/> rather than every read: each read takes the RTNL lock and asks
/// the driver (ethtool <c>get_link_ksettings</c>), which for USB adapters is a USB transfer that can wake a suspended
/// device. In between, the last value is reported; a link that goes down or changes speed shows within the interval.
/// </para>
/// </remarks>
internal sealed class LinuxNetworkSource : INetworkSource, IDisposable
{
    private const ulong BitsPerMegabit = 1_000_000;
    private const int ArpHrdLoopback = 772;
    private const int ArpHrdNone = 65534;

    private static readonly string[] TunnelPrefixes = ["tun", "tap", "wg", "ppp"];

    private readonly LinuxPlatformOptions _options;
    private readonly SysFile _netDev;
    private DeviceLineIndex _index = new([]);
    private NetworkInterfaceInfo[] _interfaces = [];
    private SysFile?[] _speedFiles = [];
    private ulong[] _speeds = [];
    private long _speedsReadAt;

    private LinuxNetworkSource(LinuxPlatformOptions options, SysFile netDev)
    {
        _options = options;
        _netDev = netDev;
    }

    public IReadOnlyList<NetworkInterfaceInfo> Interfaces => _interfaces;

    public NetworkCounterFields SupportedFields =>
        NetworkCounterFields.Bytes | NetworkCounterFields.Packets | NetworkCounterFields.LinkSpeed;

    /// <summary>How often the <c>speed</c> attributes are re-read (one sysfs read per interface).</summary>
    internal TimeSpan LinkSpeedRefreshInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Opens <c>/proc/net/dev</c> and lists the interfaces, or returns null if it is not readable.</summary>
    public static LinuxNetworkSource? TryCreate(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var netDev = SysFile.TryOpen(Path.Combine(options.ProcRoot, "net", "dev"));
        if (netDev is null)
        {
            return null;
        }

        var source = new LinuxNetworkSource(options, netDev);
        try
        {
            if (!netDev.TryRead(out var content))
            {
                source.Dispose();
                return null;
            }

            source.Discover(content);
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public DeviceReadStatus Read(Span<NetworkCounters> counters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(counters.Length, _interfaces.Length, nameof(counters));
        if (!_netDev.TryRead(out var content))
        {
            return DeviceReadStatus.Failed;
        }

        var position = 0;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            if (!TrySplit(line, out var name, out var fields))
            {
                continue;
            }

            if (!_index.TryMatch(position++, name, out var slot))
            {
                Discover(content);
                return DeviceReadStatus.Changed;
            }

            if (!TryReadCounters(fields, out counters[slot]))
            {
                return DeviceReadStatus.Failed;
            }
        }

        if (position != _index.Count)
        {
            Discover(content);
            return DeviceReadStatus.Changed;
        }

        if (Stopwatch.GetElapsedTime(_speedsReadAt) >= LinkSpeedRefreshInterval)
        {
            RefreshSpeeds();
        }

        for (var i = 0; i < _speeds.Length; i++)
        {
            counters[i].LinkSpeedBitsPerSecond = _speeds[i];
        }

        return DeviceReadStatus.Ok;
    }

    public void Dispose()
    {
        _netDev.Dispose();
        ReleaseSpeedFiles();
    }

    /// <summary>Mb/s to bit/s; virtual and disconnected interfaces report -1 or fail the read with EINVAL.</summary>
    internal static ulong? ParseSpeed(long megabits) => megabits > 0 ? (ulong)megabits * BitsPerMegabit : null;

    private void RefreshSpeeds()
    {
        for (var i = 0; i < _speedFiles.Length; i++)
        {
            _speeds[i] = _speedFiles[i] is { } file && file.TryReadInt64(out var megabits)
                ? ParseSpeed(megabits) ?? 0
                : 0;
        }

        _speedsReadAt = Stopwatch.GetTimestamp();
    }

    private void ReleaseSpeedFiles()
    {
        foreach (var file in _speedFiles)
        {
            file?.Dispose();
        }

        _speedFiles = [];
        _speeds = [];
    }

    /// <summary>
    /// Splits <c>  eth0: 368 4 …</c> at the first colon. Old kernels print no space after the colon once the byte
    /// count is wide (<c>eth0:12345678901</c>), so the colon, not whitespace, ends the name; names cannot contain
    /// one. The two header lines have no colon.
    /// </summary>
    private static bool TrySplit(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> fields)
    {
        var colon = line.IndexOf((byte)':');
        name = colon < 0 ? default : Ascii.Trim(line[..colon]);
        fields = colon < 0 ? default : line[(colon + 1)..];
        return !name.IsEmpty;
    }

    /// <summary>
    /// Receive: bytes packets errs drop fifo frame compressed multicast; transmit: bytes packets errs drop fifo
    /// colls carrier compressed.
    /// </summary>
    private static bool TryReadCounters(ReadOnlySpan<byte> fields, out NetworkCounters counters)
    {
        counters = default;
        var tokens = new TokenReader(fields);
        return tokens.TryNextUInt64(out counters.ReceivedBytes) &&
            tokens.TryNextUInt64(out counters.ReceivedPackets) && tokens.Skip(6) &&
            tokens.TryNextUInt64(out counters.SentBytes) && tokens.TryNextUInt64(out counters.SentPackets);
    }

    /// <summary>Rebuilds the interface list from a snapshot. Allocates; runs only when the table changed.</summary>
    private void Discover(ReadOnlySpan<byte> content)
    {
        var lines = new List<(byte[] Name, int Slot)>();
        var interfaces = new List<(NetworkInterfaceInfo Info, bool HasDevice)>();
        var reader = new LineReader(content);
        while (reader.TryReadLine(out var line))
        {
            if (!TrySplit(line, out var nameBytes, out _))
            {
                continue;
            }

            lines.Add((nameBytes.ToArray(), interfaces.Count));
            interfaces.Add(Describe(System.Text.Encoding.UTF8.GetString(nameBytes)));
        }

        var anyPhysical = interfaces.Any(static i => i.HasDevice && i.Info.Kind != NetworkInterfaceKind.Loopback);
        ReleaseSpeedFiles();
        _speedFiles = [.. interfaces.Select(i => SysFile.TryOpen(
            Path.Combine(_options.SysRoot, "class", "net", i.Info.Key, "speed"), 64))];
        _speeds = new ulong[_speedFiles.Length];
        RefreshSpeeds();
        _index = new DeviceLineIndex(lines);
        _interfaces =
        [
            .. interfaces.Select(i => i.Info with
            {
                CountsTowardTotal = i.Info.Kind != NetworkInterfaceKind.Loopback && (i.HasDevice || !anyPhysical),
            }),
        ];
    }

    private (NetworkInterfaceInfo Info, bool HasDevice) Describe(string name)
    {
        var directory = Path.Combine(_options.SysRoot, "class", "net", name);
        var type = ReadInt(Path.Combine(directory, "type"));
        var hasDevice = Directory.Exists(Path.Combine(directory, "device"));

        NetworkInterfaceKind kind;
        if (name == "lo" || type == ArpHrdLoopback)
        {
            kind = NetworkInterfaceKind.Loopback;
        }
        else if (Path.Exists(Path.Combine(directory, "wireless")) ||
                 Path.Exists(Path.Combine(directory, "phy80211")))
        {
            kind = NetworkInterfaceKind.Wireless;
        }
        else if (hasDevice)
        {
            kind = NetworkInterfaceKind.Ethernet;
        }
        else if (type == ArpHrdNone || TunnelPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            kind = NetworkInterfaceKind.Tunnel;
        }
        else
        {
            kind = NetworkInterfaceKind.Virtual;
        }

        var speed = ReadInt(Path.Combine(directory, "speed")) is { } megabits ? ParseSpeed(megabits) : null;
        return (new NetworkInterfaceInfo(name, name, null, kind, speed, CountsTowardTotal: false), hasDevice);
    }

    private static long? ReadInt(string path) =>
        long.TryParse(SysFile.ReadAllTextOrNull(path), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
}
