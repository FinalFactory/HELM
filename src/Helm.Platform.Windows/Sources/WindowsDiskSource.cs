using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Helm.Core.Platform;
using Helm.Core.Sensors;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Physical disk counters from <c>IOCTL_DISK_PERFORMANCE</c> on <c>\\.\PhysicalDriveN</c>. The handles are opened
/// with desired access 0, which the IOCTLs used here allow (they are FILE_ANY_ACCESS), so no elevation is needed.
/// </summary>
/// <remarks>
/// <para>
/// Busy time: DISK_PERFORMANCE has no busy counter, only <c>IdleTime</c>, the cumulative time with no request in
/// flight in 100 ns (the inverse of Task Manager's "Active time"). Between two reads, busy = elapsed - Δidle, so
/// <c>clock - IdleTime</c> is a cumulative busy counter whose absolute value is meaningless, provided the clock
/// runs at the rate IdleTime is measured with. The obvious clock, <c>QueryTime</c> (system time stamped by the
/// driver), is not good enough: measured on Windows 11 26200 against Stopwatch over 22 read pairs, ΔIdleTime of an
/// idle disk matched Stopwatch (QueryPerformanceCounter) time to a few µs, while ΔQueryTime deviated by up to
/// ±0.6 ms, so QueryTime - IdleTime went backwards between some reads and produced no or wrong active time. HELM
/// therefore stamps each read with the Stopwatch time around the IOCTL. If IdleTime is ever ahead of that clock (a
/// driver with another time base), the drive falls back to QueryTime. The counter is kept monotonic per drive, which
/// only absorbs microseconds of stamping jitter.
/// </para>
/// <para>
/// Double counting: disk.sys counts I/O per physical drive, below volumes, so partitions, dynamic volumes and
/// BitLocker are not counted twice. Mounted VHD/VHDX/ISO files (bus type FileBackedVirtual) are excluded from the
/// totals because their I/O also reaches the disk that holds the image file. Storage Spaces virtual disks (bus type
/// Spaces) are counted: their pool member disks are claimed by spaceport and do not appear as PhysicalDriveN.
/// (Not verifiable on the development machine, which has no Storage Spaces pool.)
/// </para>
/// <para>
/// Disks that can be unplugged are opened per read instead of kept open, so HELM never holds a handle that could
/// make "Safely remove hardware" fail: removable media, USB/1394/SD/MMC buses, and every disk that
/// <c>IOCTL_STORAGE_GET_HOTPLUG_INFO</c> reports as hot-pluggable (Thunderbolt/USB4 NVMe enclosures report bus NVMe with
/// fixed media, eSATA and hot-plug AHCI ports report SATA). Only the remaining fixed disks keep their handle open.
/// (No hot-pluggable disk on the development machine; the decision is unit-tested.)
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsDiskSource : IDiskSource, IDisposable
{
    private const int MaxDrives = 64;
    private const long RescanIntervalMilliseconds = 30_000;

    // StorageBusType values for which the disk can be unplugged.
    private const int BusType1394 = 0x04;
    private const int BusTypeUsb = 0x07;
    private const int BusTypeSd = 0x0C;
    private const int BusTypeMmc = 0x0D;

    private static readonly string[] DrivePaths = CreateDrivePaths();

    private readonly bool[] _known = new bool[MaxDrives];
    private DiskInfo[] _disks = [];
    private Drive[] _drives = [];
    private long _nextRescan;
    private bool _disposed;

    private WindowsDiskSource()
    {
    }

    public IReadOnlyList<DiskInfo> Disks => _disks;

    /// <summary>Drives whose handle stays open (not hot-pluggable); the others are opened per read.</summary>
    internal int KeptOpenCount => _drives.Count(static d => d.Handle != InvalidHandleValue);

    public DiskCounterFields SupportedFields =>
        DiskCounterFields.Bytes | DiskCounterFields.Operations | DiskCounterFields.BusyTime;

    public static WindowsDiskSource Create()
    {
        var source = new WindowsDiskSource();
        source.Discover();
        return source;
    }

    public DeviceReadStatus Read(Span<DiskCounters> counters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(counters.Length, _drives.Length, nameof(counters));

        var now = Environment.TickCount64;
        if (now >= _nextRescan)
        {
            _nextRescan = now + RescanIntervalMilliseconds;
            if (HasNewDrive())
            {
                Discover();
                return DeviceReadStatus.Changed;
            }
        }

        for (var i = 0; i < _drives.Length; i++)
        {
            ref var drive = ref _drives[i];
            if (!TryQueryPerformance(ref drive, out var performance, out var stamp))
            {
                // Removed or replaced: start over with the current set of drives.
                Discover();
                return DeviceReadStatus.Changed;
            }

            ref var target = ref counters[i];
            target.ReadBytes = NonNegative(performance.BytesRead);
            target.WriteBytes = NonNegative(performance.BytesWritten);
            target.ReadOperations = drive.ReadCount.Extend(performance.ReadCount, 32);
            target.WriteOperations = drive.WriteCount.Extend(performance.WriteCount, 32);
            var busy = drive.UseQueryTime
                ? BusyTicks(performance.QueryTime, performance.IdleTime)
                : BusyTicks(stamp, performance.IdleTime);
            drive.Busy = Math.Max(drive.Busy, busy);
            target.BusyTicks = drive.Busy;
        }

        return DeviceReadStatus.Ok;
    }

    /// <summary>
    /// Cumulative busy time in 100 ns: <paramref name="clock"/> minus cumulative idle time. See the class remarks
    /// for why this difference is a valid counter.
    /// </summary>
    internal static ulong BusyTicks(long clock, long idleTime) =>
        clock > idleTime && idleTime >= 0 ? (ulong)(clock - idleTime) : 0;

    /// <summary>Whether the drive can be unplugged, so its handle must not be kept open.</summary>
    internal static bool OpensPerRead(bool removableMedia, int busType, bool deviceHotplug, bool mediaRemovable) =>
        removableMedia || deviceHotplug || mediaRemovable || busType is BusType1394 or BusTypeUsb or BusTypeSd or BusTypeMmc;

    /// <summary>
    /// Model text from the storage descriptor: the product id, prefixed with the vendor id when that adds something.
    /// </summary>
    internal static string? FormatModel(string? vendor, string? product)
    {
        vendor = string.IsNullOrWhiteSpace(vendor) ? null : vendor.Trim();
        product = string.IsNullOrWhiteSpace(product) ? null : product.Trim();
        if (product is null)
        {
            return vendor;
        }

        // NVMe and SATA disks report the bus name or nothing as vendor; the product id already names the maker.
        if (vendor is null or "NVMe" or "ATA" || product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase))
        {
            return product;
        }

        return vendor + " " + product;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseAll();
    }

    private void Discover()
    {
        // Counter state of drives that stay (same number, model and size) survives, so a hotplug elsewhere does not
        // restart their extended 32-bit counters (SampleStatus.TopologyChanged contract).
        var previous = _drives;
        CloseAll();
        Array.Clear(_known);
        var disks = new List<DiskInfo>();
        var drives = new List<Drive>();
        for (var number = 0; number < MaxDrives; number++)
        {
            var handle = Open(number);
            if (handle == InvalidHandleValue)
            {
                continue;
            }

            // Opened once: a drive that cannot report counters is still "known", so rescans do not flag it as new.
            _known[number] = true;
            DiskPerformance performance;
            if (!QueryPerformance(handle, &performance, out var stamp))
            {
                _ = CloseDeviceHandle(handle);
                continue;
            }

            var descriptor = QueryDescriptor(handle);
            var hotplug = QueryHotplug(handle);
            if (OpensPerRead(descriptor.Removable, descriptor.BusType, hotplug.DeviceHotplug != 0,
                    hotplug.MediaRemovable != 0))
            {
                _ = CloseDeviceHandle(handle);
                handle = InvalidHandleValue;
            }

            var key = DrivePaths[number][4..];
            var name = descriptor.Model is null
                ? string.Create(CultureInfo.InvariantCulture, $"Disk {number}")
                : string.Create(CultureInfo.InvariantCulture, $"Disk {number} ({descriptor.Model})");
            var countsTowardTotal = descriptor.BusType != StorageBusTypeFileBackedVirtual;
            var capacity = QueryCapacity(handle, number);
            disks.Add(new DiskInfo(key, name, descriptor.Model, capacity, countsTowardTotal));
            var drive = new Drive
            {
                Number = number,
                Handle = handle,
                Model = descriptor.Model,
                Capacity = capacity,
                UseQueryTime = performance.IdleTime > stamp,
            };
            foreach (var old in previous)
            {
                if (old.Number == number && old.Model == drive.Model && old.Capacity == drive.Capacity)
                {
                    drive.ReadCount = old.ReadCount;
                    drive.WriteCount = old.WriteCount;
                    drive.Busy = old.Busy;
                    break;
                }
            }

            drives.Add(drive);
        }

        _disks = [.. disks];
        _drives = [.. drives];
        _nextRescan = Environment.TickCount64 + RescanIntervalMilliseconds;
    }

    private bool HasNewDrive()
    {
        for (var number = 0; number < MaxDrives; number++)
        {
            if (_known[number])
            {
                continue;
            }

            var handle = Open(number);
            if (handle != InvalidHandleValue)
            {
                _ = CloseDeviceHandle(handle);
                return true;
            }
        }

        return false;
    }

    private static bool TryQueryPerformance(ref Drive drive, out DiskPerformance performance, out long stamp)
    {
        DiskPerformance result = default;
        bool ok;
        stamp = 0;
        if (drive.Handle != InvalidHandleValue)
        {
            ok = QueryPerformance(drive.Handle, &result, out stamp);
        }
        else
        {
            var handle = Open(drive.Number);
            ok = handle != InvalidHandleValue && QueryPerformance(handle, &result, out stamp);
            if (handle != InvalidHandleValue)
            {
                _ = CloseDeviceHandle(handle);
            }
        }

        performance = ok ? result : default;
        return ok;
    }

    private static nint Open(int number) => OpenDeviceHandle(DrivePaths[number], 0, FileShareRead | FileShareWrite, 0,
        OpenExisting, 0, 0);

    /// <param name="handle">Open drive handle.</param>
    /// <param name="performance">Receives the counters.</param>
    /// <param name="stamp">Stopwatch time in 100 ns at the middle of the call: the clock busy time is based on.</param>
    private static bool QueryPerformance(nint handle, DiskPerformance* performance, out long stamp)
    {
        uint returned = 0;
        var before = Stopwatch.GetTimestamp();
        var ok = DeviceIoControlRaw(handle, IoctlDiskPerformance, null, 0, performance,
            (uint)sizeof(DiskPerformance), &returned, 0) && returned >= (uint)sizeof(DiskPerformance);
        var after = Stopwatch.GetTimestamp();
        stamp = Stopwatch.GetElapsedTime(0, before + ((after - before) / 2)).Ticks;
        return ok;
    }

    private static Descriptor QueryDescriptor(nint handle)
    {
        var query = new StoragePropertyQuery { PropertyId = StorageDeviceProperty, QueryType = PropertyStandardQuery };
        const int size = 1024;
        var buffer = stackalloc byte[size];
        uint returned = 0;
        if (!DeviceIoControlRaw(handle, IoctlStorageQueryProperty, &query, (uint)sizeof(StoragePropertyQuery), buffer,
                size, &returned, 0) || returned < (uint)sizeof(StorageDeviceDescriptorHead))
        {
            return default;
        }

        var content = new ReadOnlySpan<byte>(buffer, (int)returned);
        var head = MemoryMarshal.Read<StorageDeviceDescriptorHead>(content);
        var model = FormatModel(ReadAnsi(content, head.VendorIdOffset), ReadAnsi(content, head.ProductIdOffset));
        return new Descriptor(model, head.RemovableMedia != 0, head.BusType);
    }

    /// <summary>Hotplug flags; all zero when the driver does not answer (treated as fixed).</summary>
    private static StorageHotplugInfo QueryHotplug(nint handle)
    {
        StorageHotplugInfo info = default;
        uint returned = 0;
        return DeviceIoControlRaw(handle, IoctlStorageGetHotplugInfo, null, 0, &info, (uint)sizeof(StorageHotplugInfo),
            &returned, 0) && returned >= (uint)sizeof(StorageHotplugInfo)
            ? info
            : default;
    }

    private static ulong? QueryCapacity(nint handle, int number)
    {
        var opened = handle == InvalidHandleValue;
        if (opened)
        {
            handle = Open(number);
            if (handle == InvalidHandleValue)
            {
                return null;
            }
        }

        try
        {
            // DISK_GEOMETRY_EX ends in a variable part; leave room for it so the call does not fail on length.
            const int size = 256;
            var buffer = stackalloc byte[size];
            uint returned = 0;
            if (!DeviceIoControlRaw(handle, IoctlDiskGetDriveGeometryEx, null, 0, buffer, size, &returned, 0) ||
                returned < (uint)sizeof(DiskGeometryExHead))
            {
                return null;
            }

            var geometry = MemoryMarshal.Read<DiskGeometryExHead>(new ReadOnlySpan<byte>(buffer, (int)returned));
            return geometry.DiskSize > 0 ? (ulong)geometry.DiskSize : null;
        }
        finally
        {
            if (opened)
            {
                _ = CloseDeviceHandle(handle);
            }
        }
    }

    private static string? ReadAnsi(ReadOnlySpan<byte> descriptor, uint offset)
    {
        if (offset == 0 || offset >= descriptor.Length)
        {
            return null;
        }

        var text = descriptor[(int)offset..];
        var end = text.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? text : text[..end]);
    }

    /// <summary>Closes the kept handles and empties the drive list.</summary>
    private void CloseAll()
    {
        foreach (var drive in _drives)
        {
            if (drive.Handle != InvalidHandleValue)
            {
                _ = CloseDeviceHandle(drive.Handle);
            }
        }

        _drives = [];
    }

    private static string[] CreateDrivePaths()
    {
        var paths = new string[MaxDrives];
        for (var i = 0; i < paths.Length; i++)
        {
            paths[i] = string.Create(CultureInfo.InvariantCulture, $@"\\.\PhysicalDrive{i}");
        }

        return paths;
    }

    private static ulong NonNegative(long value) => value > 0 ? (ulong)value : 0;

    private struct Drive
    {
        public int Number;

        /// <summary>Open handle, or <see cref="InvalidHandleValue"/> for removable disks (opened per read).</summary>
        public nint Handle;

        /// <summary>Identity at discovery: a different disk under the same number must not inherit counter state.</summary>
        public string? Model;
        public ulong? Capacity;
        public WrappingCounter ReadCount;
        public WrappingCounter WriteCount;

        /// <summary>Last busy counter value, so stamping jitter cannot make it go backwards.</summary>
        public ulong Busy;

        /// <summary>IdleTime is ahead of the Stopwatch clock, so busy time is based on QueryTime instead.</summary>
        public bool UseQueryTime;
    }

    private readonly record struct Descriptor(string? Model, bool Removable, int BusType);
}
