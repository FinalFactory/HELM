using System.Globalization;
using System.Text;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Sources;

/// <summary>
/// Whole-disk I/O counters from <c>/proc/diskstats</c>. Partitions, loop, RAM, zram, floppy and optical devices, empty
/// devices (size 0) and hidden disks (the per-path devices of NVMe multipath) are left out. Volumes stacked on other
/// disks (device-mapper, software RAID, bcache, DRBD: anything with <c>slaves</c>, and ZFS zvols) are listed but do
/// not count toward the totals, because their I/O is already counted on the disks below them.
/// </summary>
/// <remarks>
/// <para>
/// Disks are keyed by <see cref="DiskIdentity.StableKey"/> (WWID, serial, volume UUID), not by kernel name, so ids
/// survive reboots that probe drives in another order. The kernel name (or device-mapper name) is the display name.
/// </para>
/// <para>
/// The device list is fixed at discovery. A device that is added or removed changes the table, which
/// <see cref="Read"/> notices by comparing names in place and answers with <see cref="DeviceReadStatus.Changed"/>
/// before any counter state moves; disks that stayed keep their wrap state. A disk whose size changes from 0 (card
/// reader gets a card) without a table change is picked up at the next rediscovery only.
/// </para>
/// </remarks>
internal sealed class LinuxDiskSource : IDiskSource, IDisposable
{
    /// <summary>diskstats counts sectors in 512-byte units, whatever the device's real sector size is.</summary>
    private const ulong SectorBytes = 512;

    private const ulong TicksPerMillisecond = 10_000;

    // The kernel prints io_ticks as a 32-bit millisecond count (it wraps after 49.7 days of busy time). Sector and
    // operation counts are "unsigned long": 64-bit on 64-bit kernels, 32-bit on 32-bit ones.
    private const int BusyTimeBits = 32;
    private const int NarrowCounterBits = 32;

    private static readonly string[] IgnoredPrefixes = ["loop", "ram", "zram", "fd", "sr"];

    // Volumes whose I/O also reaches disks that are counted: device-mapper, md RAID and ZFS zvols (which have no
    // slaves links to the pool's disks). Other stacked drivers (bcache, DRBD) are found through their slaves.
    private static readonly string[] VolumePrefixes = ["dm-", "md", "zd"];

    private readonly LinuxPlatformOptions _options;
    private readonly SysFile _diskstats;
    private readonly bool _wideCounters = Environment.Is64BitOperatingSystem;
    private DeviceLineIndex _index = new([]);
    private DiskInfo[] _disks = [];
    private string[] _kernelNames = [];
    private Wraps[] _wraps = [];
    private RawCounters[] _raw = [];

    private LinuxDiskSource(LinuxPlatformOptions options, SysFile diskstats)
    {
        _options = options;
        _diskstats = diskstats;
    }

    public IReadOnlyList<DiskInfo> Disks => _disks;

    public DiskCounterFields SupportedFields =>
        DiskCounterFields.Bytes | DiskCounterFields.Operations | DiskCounterFields.BusyTime;

    /// <summary>Opens <c>/proc/diskstats</c> and lists the disks, or returns null if it is not readable.</summary>
    public static LinuxDiskSource? TryCreate(LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var diskstats = SysFile.TryOpen(Path.Combine(options.ProcRoot, "diskstats"), 8192);
        if (diskstats is null)
        {
            return null;
        }

        var source = new LinuxDiskSource(options, diskstats);
        try
        {
            if (!diskstats.TryRead(out var content))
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

    public DeviceReadStatus Read(Span<DiskCounters> counters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(counters.Length, _disks.Length, nameof(counters));
        if (!_diskstats.TryRead(out var content))
        {
            return DeviceReadStatus.Failed;
        }

        // The whole table is checked and parsed first; only a complete, unchanged table advances the wrap state, so
        // a Changed or Failed read leaves every disk's state where the previous read left it.
        var position = 0;
        var lines = new LineReader(content);
        while (lines.TryReadLine(out var line))
        {
            var tokens = new TokenReader(line);
            if (!TryReadName(ref tokens, out var name))
            {
                continue;
            }

            if (!_index.TryMatch(position++, name, out var slot))
            {
                Discover(content);
                return DeviceReadStatus.Changed;
            }

            if (slot >= 0 && !TryReadRaw(ref tokens, out _raw[slot]))
            {
                return DeviceReadStatus.Failed;
            }
        }

        if (position != _index.Count)
        {
            Discover(content);
            return DeviceReadStatus.Changed;
        }

        for (var i = 0; i < _raw.Length; i++)
        {
            counters[i] = Widen(ref _wraps[i], in _raw[i]);
        }

        return DeviceReadStatus.Ok;
    }

    public void Dispose() => _diskstats.Dispose();

    /// <summary>Skips major and minor and returns the device name.</summary>
    private static bool TryReadName(ref TokenReader tokens, out ReadOnlySpan<byte> name)
    {
        name = default;
        return tokens.Skip(2) && tokens.TryNext(out name);
    }

    /// <summary>
    /// Reads the fields after the name: reads completed, reads merged, sectors read, ms reading, writes completed,
    /// writes merged, sectors written, ms writing, I/Os in progress, ms doing I/O (io_ticks), …
    /// </summary>
    private static bool TryReadRaw(ref TokenReader tokens, out RawCounters raw)
    {
        raw = default;
        return tokens.TryNextUInt64(out raw.Reads) && tokens.Skip(1) && tokens.TryNextUInt64(out raw.SectorsRead) &&
            tokens.Skip(1) && tokens.TryNextUInt64(out raw.Writes) && tokens.Skip(1) &&
            tokens.TryNextUInt64(out raw.SectorsWritten) && tokens.Skip(2) &&
            tokens.TryNextUInt64(out raw.BusyMilliseconds);
    }

    private DiskCounters Widen(ref Wraps wraps, in RawCounters raw) => new()
    {
        ReadOperations = Widen(ref wraps.Reads, raw.Reads),
        WriteOperations = Widen(ref wraps.Writes, raw.Writes),
        ReadBytes = Widen(ref wraps.SectorsRead, raw.SectorsRead) * SectorBytes,
        WriteBytes = Widen(ref wraps.SectorsWritten, raw.SectorsWritten) * SectorBytes,
        BusyTicks = wraps.BusyMilliseconds.Extend(raw.BusyMilliseconds, BusyTimeBits) * TicksPerMillisecond,
    };

    private ulong Widen(ref WrappingCounter counter, ulong raw) =>
        _wideCounters ? raw : counter.Extend(raw, NarrowCounterBits);

    /// <summary>
    /// Rebuilds the disk list from a diskstats snapshot, keeping the wrap state of disks that stayed (same kernel name
    /// and same identity). Allocates; runs only on a table change.
    /// </summary>
    private void Discover(ReadOnlySpan<byte> content)
    {
        var previous = new Dictionary<(string KernelName, string Key), Wraps>();
        for (var i = 0; i < _disks.Length; i++)
        {
            previous.TryAdd((_kernelNames[i], _disks[i].Key), _wraps[i]);
        }

        var lines = new List<(byte[] Name, int Slot)>();
        var disks = new List<(string KernelName, DiskInfo Info)>();
        var reader = new LineReader(content);
        while (reader.TryReadLine(out var line))
        {
            var tokens = new TokenReader(line);
            if (!TryReadName(ref tokens, out var nameBytes))
            {
                continue;
            }

            var kernelName = Encoding.UTF8.GetString(nameBytes);
            var disk = Describe(kernelName);
            lines.Add((nameBytes.ToArray(), disk is null ? -1 : disks.Count));
            if (disk is not null)
            {
                disks.Add((kernelName, disk));
            }
        }

        _index = new DeviceLineIndex(lines);
        _disks = [.. disks.Select(static d => d.Info)];
        _kernelNames = [.. disks.Select(static d => d.KernelName)];
        _wraps = new Wraps[_disks.Length];
        _raw = new RawCounters[_disks.Length];
        for (var i = 0; i < _disks.Length; i++)
        {
            if (previous.TryGetValue((_kernelNames[i], _disks[i].Key), out var kept))
            {
                _wraps[i] = kept;
            }
        }
    }

    /// <summary>Describes a whole disk, or returns null for devices that are not listed.</summary>
    private DiskInfo? Describe(string name)
    {
        if (IgnoredPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return null;
        }

        // Only whole disks have a /sys/block entry; partitions live below their disk.
        var directory = DiskIdentity.BlockDirectory(_options.SysRoot, name);
        if (!Directory.Exists(directory))
        {
            return null;
        }

        // The size attribute is in 512-byte sectors regardless of the logical block size.
        if (!ulong.TryParse(SysFile.ReadAllTextOrNull(Path.Combine(directory, "size")),
                NumberStyles.None, CultureInfo.InvariantCulture,
                out var sectors) || sectors == 0)
        {
            return null;
        }

        // NVMe multipath path devices (nvme0c1n1) are hidden; their I/O is also accounted on the head disk (nvme0n1).
        if (SysFile.ReadAllTextOrNull(Path.Combine(directory, "hidden")) == "1")
        {
            return null;
        }

        var isVolume = VolumePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) ||
            HasEntries(Path.Combine(directory, "slaves"));
        var displayName = name;
        if (name.StartsWith("dm-", StringComparison.Ordinal) &&
            SysFile.ReadAllTextOrNull(Path.Combine(directory, "dm", "name")) is { Length: > 0 } mapperName)
        {
            displayName = mapperName;
        }

        // For NVMe namespaces, device/ is the controller, which carries the model.
        var model = SysFile.ReadAllTextOrNull(Path.Combine(directory, "device", "model"));
        return new DiskInfo(DiskIdentity.StableKey(directory, name), displayName,
            string.IsNullOrEmpty(model) ? null : model, sectors * SectorBytes, CountsTowardTotal: !isVolume);
    }

    private static bool HasEntries(string directory)
    {
        try
        {
            return Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>One disk's counters as the kernel printed them, before widening.</summary>
    private struct RawCounters
    {
        public ulong Reads, SectorsRead, Writes, SectorsWritten, BusyMilliseconds;
    }

    /// <summary>Per-disk state to extend counters the kernel prints narrower than 64 bits.</summary>
    private struct Wraps
    {
        public WrappingCounter Reads, Writes, SectorsRead, SectorsWritten, BusyMilliseconds;
    }
}
