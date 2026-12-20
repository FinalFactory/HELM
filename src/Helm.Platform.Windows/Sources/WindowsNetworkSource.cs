using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Sources;

/// <summary>
/// Network interface counters and the current link speed from <c>GetIfEntry2</c>, one call per kept interface per
/// read. Interfaces are chosen with <c>GetIfTable2</c>: hardware interfaces that are not NDIS filter layers (the
/// "-WFP", "QoS Packet Scheduler" rows are filters stacked on the same adapter and would count its traffic again). Only
/// when the machine has no hardware interface at all (some VMs, containers) are non-filter interfaces that are up and not
/// loopback kept.
/// </summary>
/// <remarks>
/// Change detection costs no table scan in the steady state (<c>GetIfTable2</c> measured ~0.7 ms):
/// <list type="bullet">
/// <item>A kept interface whose <c>GetIfEntry2</c> fails or whose operational status differs from discovery is seen on
/// the read itself (the row is read anyway).</item>
/// <item>New or removed interfaces raise <c>NotifyIpInterfaceChange</c>; its callback (a system thread) only bumps a
/// counter, and the next read rescans, at most every 2 s.</item>
/// <item>A table rescan every 60 s catches anything the notification does not cover (a hardware interface with no IP
/// binding), or every 5 s when the notification could not be registered.</item>
/// </list>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsNetworkSource : INetworkSource, IDisposable
{
    private const long NotifiedRescanSpacingMilliseconds = 2_000;
    private const long SafetyRescanIntervalMilliseconds = 60_000;
    private const long PollingRescanIntervalMilliseconds = 5_000;
    private const ushort AddressFamilyUnspecified = 0;

    private NetworkInterfaceInfo[] _interfaces = [];
    private Selected[] _selected = [];
    private Selected[] _scratch = new Selected[16];
    private MibIfRow2 _row;
    private long _nextRescan;
    private long _earliestNotifiedRescan;
    private long _rescanInterval = PollingRescanIntervalMilliseconds;

    // Written by the notification callback on another thread: native memory, so the pointer stays valid however the GC
    // moves this object, and freed only after CancelMibChangeNotify2 has waited for running callbacks.
    private int* _notifications;
    private int _handledNotifications;
    private nint _notificationHandle;
    private bool _disposed;

    private WindowsNetworkSource()
    {
    }

    public IReadOnlyList<NetworkInterfaceInfo> Interfaces => _interfaces;

    public NetworkCounterFields SupportedFields =>
        NetworkCounterFields.Bytes | NetworkCounterFields.Packets | NetworkCounterFields.LinkSpeed;

    /// <summary>Whether interface changes are pushed by <c>NotifyIpInterfaceChange</c> instead of polled.</summary>
    internal bool HasChangeNotification => _notificationHandle != 0;

    /// <summary>Full <c>GetIfTable2</c> scans done by reads (not counting discovery after a change).</summary>
    internal int TableScanCount { get; private set; }

    /// <summary>Interface change notifications received so far.</summary>
    internal int NotificationCount => _notifications is null ? 0 : Volatile.Read(ref *_notifications);

    public static WindowsNetworkSource Create() => Create(initialNotification: false);

    /// <param name="initialNotification">
    /// Asks for one notification right after registering; tests use it to exercise the callback path.
    /// </param>
    internal static WindowsNetworkSource Create(bool initialNotification)
    {
        var source = new WindowsNetworkSource();
        try
        {
            if (!source.Discover())
            {
                throw new InvalidOperationException("GetIfTable2 failed.");
            }

            source.Subscribe(initialNotification);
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(counters.Length, _selected.Length, nameof(counters));

        if (IsRescanDue())
        {
            TableScanCount++;
            if (HasChanged())
            {
                return Discover() ? DeviceReadStatus.Changed : DeviceReadStatus.Failed;
            }
        }

        for (var i = 0; i < _selected.Length; i++)
        {
            _row = default;
            _row.InterfaceLuid = _selected[i].Luid;
            uint status;
            fixed (MibIfRow2* row = &_row)
            {
                status = GetIfEntry2(row);
            }

            // Gone (ERROR_FILE_NOT_FOUND), unreadable, or its status changed (which decides the fallback selection):
            // rebuild the list. Nothing written so far counts.
            if (status != 0 || _row.OperStatus != _selected[i].OperStatus)
            {
                return Discover() ? DeviceReadStatus.Changed : DeviceReadStatus.Failed;
            }

            ref var target = ref counters[i];
            target.ReceivedBytes = _row.InOctets;
            target.SentBytes = _row.OutOctets;
            target.ReceivedPackets = _row.InUcastPkts + _row.InNUcastPkts;
            target.SentPackets = _row.OutUcastPkts + _row.OutNUcastPkts;
            target.LinkSpeedBitsPerSecond = ToLinkSpeed(_row.ReceiveLinkSpeed) ?? 0;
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
        if (_notificationHandle != 0)
        {
            // Waits for callbacks that are running, so the counter can be freed afterwards.
            _ = CancelMibChangeNotify2(_notificationHandle);
            _notificationHandle = 0;
        }

        if (_notifications is not null)
        {
            NativeMemory.Free(_notifications);
            _notifications = null;
        }
    }

    /// <summary>
    /// Interface kind from the IANA ifType; Ethernet without hardware (Hyper-V vEthernet, VPN adapters) is virtual.
    /// </summary>
    internal static NetworkInterfaceKind ToKind(uint ifType, bool hardware) => ifType switch
    {
        IfTypeEthernet => hardware ? NetworkInterfaceKind.Ethernet : NetworkInterfaceKind.Virtual,
        IfTypeWireless => NetworkInterfaceKind.Wireless,
        IfTypeLoopback => NetworkInterfaceKind.Loopback,
        IfTypeTunnel => NetworkInterfaceKind.Tunnel,
        IfTypeWwanPp or IfTypeWwanPp2 => NetworkInterfaceKind.Cellular,
        _ => NetworkInterfaceKind.Other,
    };

    /// <summary>Link speed in bit/s; 0 and ULONG64_MAX mean unknown.</summary>
    internal static ulong? ToLinkSpeed(ulong bitsPerSecond) =>
        bitsPerSecond is 0 or ulong.MaxValue ? null : bitsPerSecond;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnInterfaceChange(void* context, void* row, int notificationType) =>
        Interlocked.Increment(ref *(int*)context);

    private void Subscribe(bool initialNotification)
    {
        _notifications = (int*)NativeMemory.AllocZeroed(sizeof(int));
        nint handle = 0;
        if (NotifyIpInterfaceChange(AddressFamilyUnspecified, &OnInterfaceChange, _notifications,
                initialNotification ? (byte)1 : (byte)0, &handle) == 0)
        {
            _notificationHandle = handle;
            _rescanInterval = SafetyRescanIntervalMilliseconds;
            _nextRescan = Environment.TickCount64 + _rescanInterval;
        }
    }

    private bool IsRescanDue()
    {
        var now = Environment.TickCount64;
        var notifications = NotificationCount;
        var notified = notifications != _handledNotifications && now >= _earliestNotifiedRescan;
        if (!notified && now < _nextRescan)
        {
            return false;
        }

        // A notification that arrives during the scan below stays unhandled and causes the next rescan.
        _handledNotifications = notifications;
        _earliestNotifiedRescan = now + NotifiedRescanSpacingMilliseconds;
        _nextRescan = now + _rescanInterval;
        return true;
    }

    private bool Discover()
    {
        MibIfTable2* table = null;
        if (GetIfTable2(&table) != 0 || table is null)
        {
            return false;
        }

        try
        {
            var count = Select(table, ref _scratch);
            var interfaces = new NetworkInterfaceInfo[count];
            var selected = new Selected[count];
            for (var i = 0; i < count; i++)
            {
                selected[i] = _scratch[i];
                var row = RowAt(table, _scratch[i].Row);
                var hardware = (row->InterfaceAndOperStatusFlags & IfFlagHardwareInterface) != 0;
                var kind = ToKind(row->Type, hardware);
                var key = row->InterfaceGuid.ToString("D");
                var alias = ReadString(row->Alias);
                var description = ReadString(row->Description);
                var name = alias.Length > 0 ? alias : description.Length > 0 ? description : key;
                // Tunnels carry traffic that also crosses a physical interface. Interfaces kept by the fallback rule
                // (no hardware interface exists) count, or the total would never be available on such machines.
                var countsTowardTotal = kind is not (NetworkInterfaceKind.Loopback or NetworkInterfaceKind.Tunnel);
                interfaces[i] = new NetworkInterfaceInfo(key, name, description.Length > 0 ? description : null, kind,
                    ToLinkSpeed(row->ReceiveLinkSpeed), countsTowardTotal);
            }

            _interfaces = interfaces;
            _selected = selected;
            _nextRescan = Environment.TickCount64 + _rescanInterval;
            return true;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// <summary>True when the kept set or the status of a kept interface differs from a fresh table.</summary>
    private bool HasChanged()
    {
        MibIfTable2* table = null;
        if (GetIfTable2(&table) != 0 || table is null)
        {
            return false;
        }

        try
        {
            var count = Select(table, ref _scratch);
            if (count != _selected.Length)
            {
                return true;
            }

            for (var i = 0; i < count; i++)
            {
                var index = IndexOf(_selected, _scratch[i].Luid);
                if (index < 0 || _selected[index].OperStatus != _scratch[i].OperStatus)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// <summary>Writes the interfaces to keep into <paramref name="result"/> and returns how many there are.</summary>
    private static int Select(MibIfTable2* table, ref Selected[] result)
    {
        var rows = (int)table->NumEntries;
        if (result.Length < rows)
        {
            // Grows only when the machine gains interfaces.
            result = new Selected[rows];
        }

        var count = 0;
        for (var i = 0; i < rows; i++)
        {
            var row = RowAt(table, i);
            var flags = row->InterfaceAndOperStatusFlags;
            if ((flags & IfFlagHardwareInterface) != 0 && (flags & IfFlagFilterInterface) == 0)
            {
                result[count++] = new Selected(row->InterfaceLuid, row->OperStatus, i);
            }
        }

        if (count > 0)
        {
            return count;
        }

        for (var i = 0; i < rows; i++)
        {
            var row = RowAt(table, i);
            if ((row->InterfaceAndOperStatusFlags & IfFlagFilterInterface) == 0 && row->OperStatus == IfOperStatusUp &&
                row->Type != IfTypeLoopback)
            {
                result[count++] = new Selected(row->InterfaceLuid, row->OperStatus, i);
            }
        }

        return count;
    }

    private static MibIfRow2* RowAt(MibIfTable2* table, int index) =>
        (MibIfRow2*)((byte*)table + sizeof(MibIfTable2)) + index;

    private static int IndexOf(Selected[] selected, ulong luid)
    {
        for (var i = 0; i < selected.Length; i++)
        {
            if (selected[i].Luid == luid)
            {
                return i;
            }
        }

        return -1;
    }

    private static string ReadString(char* text) =>
        new(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text));

    /// <param name="Luid">Interface LUID, the key for <c>GetIfEntry2</c>.</param>
    /// <param name="OperStatus">Operational status when selected.</param>
    /// <param name="Row">Row index in the table it was selected from (valid only while that table is alive).</param>
    private readonly record struct Selected(ulong Luid, int OperStatus, int Row);
}
