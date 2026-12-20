namespace Helm.Core.Platform;

/// <summary>Result of reading a device list with counters (disks, network interfaces).</summary>
public enum DeviceReadStatus : byte
{
    /// <summary>Counters were written for every device in the current list.</summary>
    Ok,

    /// <summary>
    /// The set of devices changed. The source updated its device list; counters were not written.
    /// The caller rediscovers and reads again with the new list.
    /// </summary>
    Changed,

    /// <summary>Nothing could be read.</summary>
    Failed,
}

/// <summary>Raw counters of block devices.</summary>
/// <remarks>
/// Called only from the sampling thread. <see cref="Disks"/> stays the same object until <see cref="Read"/>
/// returns <see cref="DeviceReadStatus.Changed"/>.
/// </remarks>
public interface IDiskSource
{
    IReadOnlyList<DiskInfo> Disks { get; }

    DiskCounterFields SupportedFields { get; }

    /// <summary>Writes cumulative counters for each entry of <see cref="Disks"/>, in the same order.</summary>
    DeviceReadStatus Read(Span<DiskCounters> counters);
}

/// <param name="Key">
/// Persistent device identity, stable across reboots where the OS allows it (Linux: WWID, model + serial or dm/md
/// UUID, else the kernel name; Windows: <c>PhysicalDriveN</c>, see open questions). Used in ids, so every provider
/// that attaches to the disk (temperatures) must derive the same key.
/// </param>
/// <param name="Name">Display name.</param>
/// <param name="Model">Device model, or null when unknown.</param>
/// <param name="CapacityBytes">Size in bytes, or null when unknown.</param>
/// <param name="CountsTowardTotal">
/// False for devices whose I/O is already counted on another device (partitions, device-mapper, RAID members' parent),
/// so system-wide totals do not count bytes twice.
/// </param>
public sealed record DiskInfo(string Key, string Name, string? Model, ulong? CapacityBytes, bool CountsTowardTotal);

/// <summary>Cumulative disk counters since an arbitrary point (usually boot).</summary>
public struct DiskCounters
{
    public ulong ReadBytes;
    public ulong WriteBytes;
    public ulong ReadOperations;
    public ulong WriteOperations;

    /// <summary>Time with at least one I/O in flight, in <see cref="TimeSpan"/> ticks (100 ns).</summary>
    public ulong BusyTicks;
}

[Flags]
public enum DiskCounterFields
{
    None = 0,
    Bytes = 1 << 0,
    Operations = 1 << 1,
    BusyTime = 1 << 2,
}

/// <summary>Raw counters of network interfaces.</summary>
/// <remarks>Same threading and list rules as <see cref="IDiskSource"/>.</remarks>
public interface INetworkSource
{
    IReadOnlyList<NetworkInterfaceInfo> Interfaces { get; }

    NetworkCounterFields SupportedFields { get; }

    /// <summary>Writes cumulative counters for each entry of <see cref="Interfaces"/>, in the same order.</summary>
    DeviceReadStatus Read(Span<NetworkCounters> counters);
}

public enum NetworkInterfaceKind : byte
{
    Other,
    Ethernet,
    Wireless,
    Loopback,
    Tunnel,
    Virtual,
    Cellular,
}

/// <param name="Key">Stable OS key (<c>eth0</c>, <c>en0</c>, the interface GUID on Windows); used in ids.</param>
/// <param name="Name">Display name ("Ethernet 2", "wlan0").</param>
/// <param name="Description">Adapter description, or null.</param>
/// <param name="Kind">Interface kind.</param>
/// <param name="LinkSpeedBitsPerSecond">
/// Link speed at discovery, or null when unknown. Sources that support <see cref="NetworkCounterFields.LinkSpeed"/>
/// report the current speed on every read instead.
/// </param>
/// <param name="CountsTowardTotal">
/// False for loopback and virtual interfaces whose traffic is already counted on a physical interface.
/// </param>
public sealed record NetworkInterfaceInfo(
    string Key,
    string Name,
    string? Description,
    NetworkInterfaceKind Kind,
    ulong? LinkSpeedBitsPerSecond,
    bool CountsTowardTotal);

/// <summary>Cumulative interface counters. 64-bit; extend narrower OS counters with <see cref="Sensors.WrappingCounter"/>.</summary>
public struct NetworkCounters
{
    public ulong ReceivedBytes;
    public ulong SentBytes;
    public ulong ReceivedPackets;
    public ulong SentPackets;

    /// <summary>Current link speed in bits per second, 0 when unknown or down. Wi-Fi rates change continuously.</summary>
    public ulong LinkSpeedBitsPerSecond;
}

[Flags]
public enum NetworkCounterFields
{
    None = 0,
    Bytes = 1 << 0,
    Packets = 1 << 1,

    /// <summary><see cref="NetworkCounters.LinkSpeedBitsPerSecond"/> is filled on every read.</summary>
    LinkSpeed = 1 << 2,
}
