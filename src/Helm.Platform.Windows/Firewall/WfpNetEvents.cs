using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Network;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Firewall;

/// <summary>
/// Connections the Windows Filtering Platform dropped recently (classify-drop net events: the firewall and any other
/// WFP filter blocked them), read with <c>FwpmNetEventEnum2</c>. Windows keeps these events in a small in-memory ring
/// (they are collected by default); reading them needs administrator rights.
/// </summary>
/// <remarks>
/// Each event carries the time, direction, protocol, local and remote address and port, and the application as an
/// NT device path (<c>\device\harddiskvolume3\program files\app\app.exe</c>), which is mapped back to a drive letter.
/// WFP does not record the process id, so <see cref="BlockedConnection.ProcessId"/> is 0.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static unsafe class WfpNetEvents
{
    private const uint BatchSize = 256;

    /// <summary>Most events read per call; the ring Windows keeps is smaller than this.</summary>
    private const int MaxEvents = 5000;

    /// <summary>Whether the events can be read here (opens the engine and an enumeration over an empty range).</summary>
    public static bool CanRead(out uint error)
    {
        var now = DateTime.UtcNow.ToFileTimeUtc();
        return Enumerate(now, now, null, out error);
    }

    /// <summary>Blocked connections since <paramref name="since"/>, newest first.</summary>
    public static bool TryRead(DateTimeOffset since, List<BlockedConnection> into, out uint error)
    {
        var start = since.UtcDateTime.ToFileTimeUtc();
        var end = DateTime.UtcNow.ToFileTimeUtc();
        var drives = DriveMap.Create();
        var ok = Enumerate(start, end, e =>
        {
            if (Convert(e, drives) is { } blocked)
            {
                into.Add(blocked);
            }
        }, out error);
        into.Sort(static (a, b) => b.Time.CompareTo(a.Time));
        return ok;
    }

    /// <summary>Maps one classify-drop event; null for other event types.</summary>
    internal static BlockedConnection? Convert(FwpmNetEvent2* e, DriveMap drives)
    {
        if (e->Type != FwpmNetEventTypeClassifyDrop)
        {
            return null;
        }

        var direction = FirewallDirection.Outbound;
        if (e->ClassifyDrop is not null)
        {
            direction = e->ClassifyDrop->MsFwpDirection is MsFwpDirectionIn or 1
                ? FirewallDirection.Inbound
                : FirewallDirection.Outbound;
        }

        var flags = e->Flags;
        var v6 = (flags & FwpmNetEventFlagIpVersionSet) != 0 && e->IpVersion == FwpIpVersionV6;
        var protocol = (flags & FwpmNetEventFlagIpProtocolSet) != 0 && e->IpProtocol == 17
            ? TransportProtocol.Udp
            : TransportProtocol.Tcp;
        IPEndPoint? local = null;
        IPEndPoint? remote = null;
        if ((flags & FwpmNetEventFlagLocalAddrSet) != 0)
        {
            local = new IPEndPoint(Address(e->LocalAddress, v6, e->ScopeId),
                (flags & FwpmNetEventFlagLocalPortSet) != 0 ? e->LocalPort : 0);
        }

        if ((flags & FwpmNetEventFlagRemoteAddrSet) != 0)
        {
            remote = new IPEndPoint(Address(e->RemoteAddress, v6, 0),
                (flags & FwpmNetEventFlagRemotePortSet) != 0 ? e->RemotePort : 0);
        }

        string? program = null;
        if ((flags & FwpmNetEventFlagAppIdSet) != 0 && e->AppIdData is not null && e->AppIdSize >= 2)
        {
            var text = new ReadOnlySpan<char>(e->AppIdData, (int)(e->AppIdSize / 2));
            var end = text.IndexOf('\0');
            program = drives.ToDosPath(end >= 0 ? text[..end] : text);
        }

        return new BlockedConnection(DateTimeOffset.FromFileTime(e->TimeStamp), direction, protocol, local, remote, 0,
            program);
    }

    /// <summary>WFP stores an IPv4 address as a UINT32 in host byte order.</summary>
    private static IPAddress Address(byte* bytes, bool v6, uint scope) => v6
        ? new IPAddress(new ReadOnlySpan<byte>(bytes, 16), scope)
        : new IPAddress(BinaryPrimitives.ReverseEndianness(*(uint*)bytes));

    private delegate void EventVisitor(FwpmNetEvent2* netEvent);

    private static bool Enumerate(long start, long end, EventVisitor? visit, out uint error)
    {
        nint engine = 0;
        error = FwpmEngineOpen0(null, RpcCAuthnWinNt, null, null, &engine);
        if (error != 0)
        {
            return false;
        }

        nint enumHandle = 0;
        try
        {
            var template = new FwpmNetEventEnumTemplate { StartTime = start, EndTime = end };
            error = FwpmNetEventCreateEnumHandle0(engine, &template, &enumHandle);
            if (error != 0 || visit is null)
            {
                return error == 0;
            }

            var total = 0;
            while (total < MaxEvents)
            {
                FwpmNetEvent2** entries = null;
                uint returned = 0;
                error = FwpmNetEventEnum2(engine, enumHandle, BatchSize, &entries, &returned);
                if (error != 0)
                {
                    return false;
                }

                try
                {
                    for (var i = 0; i < returned; i++)
                    {
                        visit(entries[i]);
                    }
                }
                finally
                {
                    if (entries is not null)
                    {
                        FwpmFreeMemory0((void**)&entries);
                    }
                }

                total += (int)returned;
                if (returned < BatchSize)
                {
                    break;
                }
            }

            return true;
        }
        finally
        {
            if (enumHandle != 0)
            {
                _ = FwpmNetEventDestroyEnumHandle0(engine, enumHandle);
            }

            _ = FwpmEngineClose0(engine);
        }
    }

    /// <summary>NT device names of the drive letters (<c>\Device\HarddiskVolume3</c> → <c>C:</c>).</summary>
    internal sealed class DriveMap
    {
        private readonly List<(string Device, string Drive)> _devices;

        internal DriveMap(List<(string Device, string Drive)> devices) => _devices = devices;

        public static DriveMap Create()
        {
            var devices = new List<(string, string)>();
            var buffer = stackalloc char[1024];
            for (var letter = 'A'; letter <= 'Z'; letter++)
            {
                var drive = letter + ":";
                var length = QueryDosDevice(drive, buffer, 1024);
                if (length > 0)
                {
                    var target = new ReadOnlySpan<char>(buffer, (int)length);
                    var end = target.IndexOf('\0');
                    devices.Add((new string(end >= 0 ? target[..end] : target), drive));
                }
            }

            return new DriveMap(devices);
        }

        /// <summary>A DOS path for an NT device path; the device path itself when no drive matches.</summary>
        public string ToDosPath(ReadOnlySpan<char> devicePath)
        {
            foreach (var (device, drive) in _devices)
            {
                if (devicePath.Length > device.Length && devicePath[device.Length] == '\\' &&
                    devicePath.StartsWith(device, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Concat(drive, devicePath[device.Length..]);
                }
            }

            return devicePath.ToString();
        }
    }
}
