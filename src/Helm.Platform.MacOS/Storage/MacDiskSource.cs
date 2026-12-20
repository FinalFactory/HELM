using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Storage;

/// <summary>
/// Per-disk byte and operation counters from the <c>Statistics</c> dictionary of every
/// <c>IOBlockStorageDriver</c> (IOStorageFamily <c>IOBlockStorageDriver.h</c>), the same source as
/// <c>iostat</c>. macOS exposes no busy time, so <see cref="DiskCounterFields.BusyTime"/> is not supported.
/// </summary>
/// <remarks>
/// The driver objects stay retained between reads; the set is re-enumerated at most every
/// <see cref="RescanInterval"/> (or immediately when a driver stops answering), and that re-enumeration compares
/// BSD names in place, so a steady state allocates nothing. A changed set is detected before any counter is read
/// (or, for a driver that stops answering, before the counters are used), so the standard provider never advances
/// its rates on a read that returns <see cref="DeviceReadStatus.Changed"/>.
/// </remarks>
[SupportedOSPlatform("macos")]
internal sealed class MacDiskSource : IDiskSource, IDisposable
{
    public static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(30);

    // BSD names are short ("disk12"); IOKit io_name_t is 128 bytes, which bounds every name we could get.
    private const int MaxNameLength = 128;

    private readonly CFKey _statisticsKey = new("Statistics");
    private readonly CFKey _bytesReadKey = new("Bytes (Read)");
    private readonly CFKey _bytesWrittenKey = new("Bytes (Write)");
    private readonly CFKey _readsKey = new("Operations (Read)");
    private readonly CFKey _writesKey = new("Operations (Write)");
    private readonly CFKey _bsdNameKey = new("BSD Name");
    private readonly CFKey _wholeKey = new("Whole");
    private readonly CFKey _sizeKey = new("Size");
    private readonly CFKey _deviceCharacteristicsKey = new("Device Characteristics");
    private readonly CFKey _productNameKey = new("Product Name");
    private readonly CFKey _protocolCharacteristicsKey = new("Protocol Characteristics");
    private readonly CFKey _interconnectLocationKey = new("Physical Interconnect Location");

    private uint[] _drivers = [];
    private byte[][] _names = [];
    private IReadOnlyList<DiskInfo> _disks = [];
    private long _nextRescan;

    // Scratch space of a rescan, reused so an unchanged set allocates nothing.
    private uint[] _scanDrivers = new uint[16];
    private byte[] _scanNames = new byte[16 * MaxNameLength];
    private int[] _scanNameLengths = new int[16];
    private bool _disposed;

    /// <summary>
    /// Enumerates the disks. An empty set is allowed: the next rescan that finds one reports
    /// <see cref="DeviceReadStatus.Changed"/>.
    /// </summary>
    public MacDiskSource() => Rescan();

    public IReadOnlyList<DiskInfo> Disks => _disks;

    public DiskCounterFields SupportedFields => DiskCounterFields.Bytes | DiskCounterFields.Operations;

    public DeviceReadStatus Read(Span<DiskCounters> counters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (counters.Length < _drivers.Length)
        {
            return DeviceReadStatus.Failed;
        }

        if (Stopwatch.GetTimestamp() >= _nextRescan && !Rescan())
        {
            return DeviceReadStatus.Changed;
        }

        for (var i = 0; i < _drivers.Length; i++)
        {
            if (!TryReadStatistics(_drivers[i], out counters[i]))
            {
                // A driver that stops answering usually means the disk went away: check now, not in 30 s.
                // If the set is still the same, this read is unusable but nothing changed.
                return Rescan() ? DeviceReadStatus.Failed : DeviceReadStatus.Changed;
            }
        }

        return DeviceReadStatus.Ok;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseAll(_drivers);
        _drivers = [];
        _statisticsKey.Dispose();
        _bytesReadKey.Dispose();
        _bytesWrittenKey.Dispose();
        _readsKey.Dispose();
        _writesKey.Dispose();
        _bsdNameKey.Dispose();
        _wholeKey.Dispose();
        _sizeKey.Dispose();
        _deviceCharacteristicsKey.Dispose();
        _productNameKey.Dispose();
        _protocolCharacteristicsKey.Dispose();
        _interconnectLocationKey.Dispose();
    }

    private bool TryReadStatistics(uint driver, out DiskCounters counters)
    {
        counters = default;
        var statistics = NativeMethods.IORegistryEntryCreateCFProperty(driver, _statisticsKey.Handle, 0, 0);
        if (statistics == 0)
        {
            return false;
        }

        try
        {
            if (!CF.IsDictionary(statistics) ||
                !TryGetCounter(statistics, _bytesReadKey, out counters.ReadBytes) ||
                !TryGetCounter(statistics, _bytesWrittenKey, out counters.WriteBytes) ||
                !TryGetCounter(statistics, _readsKey, out counters.ReadOperations) ||
                !TryGetCounter(statistics, _writesKey, out counters.WriteOperations))
            {
                counters = default;
                return false;
            }

            return true;
        }
        finally
        {
            NativeMethods.CFRelease(statistics);
        }
    }

    private static bool TryGetCounter(nint dictionary, CFKey key, out ulong value)
    {
        // The counters are UInt64 stored in CFNumbers; SInt64 is the widest CF integer type, reinterpreted.
        var ok = CF.TryGetInt64(NativeMethods.CFDictionaryGetValue(dictionary, key.Handle), out var signed);
        value = unchecked((ulong)signed);
        return ok;
    }

    /// <summary>
    /// Enumerates the drivers. Keeps the current set and returns true when the BSD names are the same; otherwise
    /// adopts the new set (allocating its descriptions) and returns false.
    /// </summary>
    private bool Rescan()
    {
        _nextRescan = Stopwatch.GetTimestamp() + (long)(RescanInterval.TotalSeconds * Stopwatch.Frequency);
        var count = Enumerate();
        if (count < 0)
        {
            // Enumeration failed: keep what we have; reads decide whether it still works.
            return true;
        }

        if (SameSet(count))
        {
            ReleaseAll(_scanDrivers.AsSpan(0, count));
            return true;
        }

        Adopt(count);
        return false;
    }

    /// <summary>
    /// Fills the scan buffers with retained drivers that have a whole-disk media child. -1 on failure.
    /// </summary>
    private unsafe int Enumerate()
    {
        uint iterator = 0;
        var matching = IORegistry.Matching("IOBlockStorageDriver\0"u8);
        if (matching == 0 ||
            NativeMethods.IOServiceGetMatchingServices(NativeMethods.IOMainPortDefault, matching, &iterator) !=
            NativeMethods.KernSuccess)
        {
            return -1;
        }

        var count = 0;
        try
        {
            uint driver;
            Span<byte> name = stackalloc byte[MaxNameLength];
            while ((driver = NativeMethods.IOIteratorNext(iterator)) != 0)
            {
                var length = ReadWholeDiskName(driver, name);
                if (length <= 0)
                {
                    IORegistry.Release(driver);
                    continue;
                }

                EnsureScanCapacity(count + 1);
                _scanDrivers[count] = driver;
                name[..length].CopyTo(_scanNames.AsSpan(count * MaxNameLength));
                _scanNameLengths[count] = length;
                count++;
            }
        }
        finally
        {
            IORegistry.Release(iterator);
        }

        return count;
    }

    /// <summary>BSD name of the driver's whole-disk IOMedia child (<c>disk0</c>), or -1.</summary>
    private int ReadWholeDiskName(uint driver, Span<byte> destination)
    {
        var media = IORegistry.GetChild(driver);
        if (media == 0)
        {
            return -1; // No medium (empty card reader or optical drive).
        }

        try
        {
            if (!IORegistry.ConformsTo(media, "IOMedia\0"u8) ||
                !IORegistry.TryGetBoolean(media, _wholeKey, out var whole) || !whole)
            {
                return -1;
            }

            var length = IORegistry.CopyUtf8(media, _bsdNameKey, destination);
            return length > 0 && DiskClassification.IsWholeDiskName(destination[..length]) ? length : -1;
        }
        finally
        {
            IORegistry.Release(media);
        }
    }

    private bool SameSet(int count)
    {
        if (count != _names.Length)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            var name = _scanNames.AsSpan(i * MaxNameLength, _scanNameLengths[i]);
            var index = -1;
            for (var j = 0; j < _names.Length; j++)
            {
                if (name.SequenceEqual(_names[j]))
                {
                    index = j;
                    break;
                }
            }

            // Same name but another kernel object: the disk was replaced and its BSD name reused.
            if (index < 0 || NativeMethods.IOObjectIsEqualTo(_scanDrivers[i], _drivers[index]) == 0)
            {
                return false;
            }
        }

        return true;
    }

    private void Adopt(int count)
    {
        ReleaseAll(_drivers);
        var drivers = new uint[count];
        var names = new byte[count][];
        var disks = new DiskInfo[count];
        for (var i = 0; i < count; i++)
        {
            drivers[i] = _scanDrivers[i];
            names[i] = _scanNames.AsSpan(i * MaxNameLength, _scanNameLengths[i]).ToArray();
            disks[i] = Describe(drivers[i], System.Text.Encoding.UTF8.GetString(names[i]));
        }

        _drivers = drivers;
        _names = names;
        _disks = Array.AsReadOnly(disks);
    }

    private DiskInfo Describe(uint driver, string key)
    {
        var model = IORegistry.SearchParentsDictionaryString(driver, _deviceCharacteristicsKey, _productNameKey);
        var location = IORegistry.SearchParentsDictionaryString(driver, _protocolCharacteristicsKey,
            _interconnectLocationKey);

        ulong? capacity = null;
        var media = IORegistry.GetChild(driver);
        if (media != 0)
        {
            if (IORegistry.TryGetInt64(media, _sizeKey, out var size) && size > 0)
            {
                capacity = (ulong)size;
            }

            IORegistry.Release(media);
        }

        var synthesized = false;
        var device = IORegistry.GetParent(driver);
        if (device != 0)
        {
            synthesized = IORegistry.ConformsTo(device, "AppleAPFSContainer\0"u8) ||
                IORegistry.ConformsTo(device, "IOHDIXHDDrive\0"u8) ||
                IORegistry.ConformsTo(device, "AppleDiskImageDevice\0"u8);
            IORegistry.Release(device);
        }

        var name = model is null ? key : $"{model} ({key})";
        return new DiskInfo(key, name, model, capacity, DiskClassification.CountsTowardTotal(location, synthesized));
    }

    private void EnsureScanCapacity(int count)
    {
        if (count <= _scanDrivers.Length)
        {
            return;
        }

        var capacity = Math.Max(count, _scanDrivers.Length * 2);
        Array.Resize(ref _scanDrivers, capacity);
        Array.Resize(ref _scanNameLengths, capacity);
        Array.Resize(ref _scanNames, capacity * MaxNameLength);
    }

    private static void ReleaseAll(ReadOnlySpan<uint> objects)
    {
        foreach (var obj in objects)
        {
            if (obj != 0)
            {
                IORegistry.Release(obj);
            }
        }
    }
}

/// <summary>Disk naming and total-counting rules. Pure, so they are tested on any OS.</summary>
internal static class DiskClassification
{
    /// <summary>Whole disks are <c>disk</c> + unit number; slices (<c>disk0s1</c>) are not.</summary>
    public static bool IsWholeDiskName(ReadOnlySpan<byte> name)
    {
        if (name.Length <= 4 || !name.StartsWith("disk"u8))
        {
            return false;
        }

        foreach (var c in name[4..])
        {
            if (c is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a disk's I/O belongs in the system total. Heuristics, since IOKit has no "is physical" flag:
    /// a disk whose Protocol Characteristics give the interconnect location <c>File</c> or <c>RAM</c>
    /// (<c>kIOPropertyInterconnectFileKey</c>/<c>kIOPropertyInterconnectRAMKey</c>, IOStorageProtocolCharacteristics.h)
    /// is a disk image or RAM disk whose I/O lands on another disk; <paramref name="synthesized"/> is set for APFS
    /// synthesized container disks (provider class <c>AppleAPFSContainer</c>) and disk image devices
    /// (<c>IOHDIXHDDrive</c>, <c>AppleDiskImageDevice</c>), which only forward I/O to their physical store.
    /// </summary>
    public static bool CountsTowardTotal(string? interconnectLocation, bool synthesized) =>
        !synthesized && interconnectLocation is not ("File" or "RAM");
}
