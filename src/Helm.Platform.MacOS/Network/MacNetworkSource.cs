using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Network;

/// <summary>
/// Interface counters, one syscall per tick for every interface. Preferred source:
/// <c>sysctl {CTL_NET, PF_LINK, NETLINK_GENERIC, IFMIB_IFALLDATA, 0, IFDATA_GENERAL}</c>
/// (<c>net.link.generic.ifalldata</c>),
/// whose <c>if_data64</c> counters are 64-bit and unrounded for any process (xnu bsd/net/if_mib.c, unchanged from
/// macOS 10.13 to 26). Fallback when that fails: <c>NET_RT_IFLIST2</c>, whose byte counters are rounded to 1 KiB and,
/// since macOS 13, truncated to 32 bits for non-Apple binaries; they are widened with
/// <see cref="Helm.Core.Sensors.WrappingCounter"/> and keep the 1 KiB granularity
/// (see <see cref="InterfaceListFormat.RouteMessages"/>). <c>getifaddrs</c> is no alternative: its <c>if_data</c>
/// counters are 32-bit. Link speed (<c>ifi_baudrate</c>) comes from the same buffer on every read.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacNetworkSource : INetworkSource
{
    // CTL_NET, PF_LINK, NETLINK_GENERIC, IFMIB_IFALLDATA, unused, IFDATA_GENERAL (bsd/net/if_mib.h).
    private static readonly int[] InterfaceMib =
    [
        RouteConstants.CtlNet, RouteConstants.PfLink, RouteConstants.NetLinkGeneric, RouteConstants.IfMibIfAllData, 0,
        RouteConstants.IfDataGeneral,
    ];

    // CTL_NET, PF_ROUTE, protocol 0, address family 0 (all), NET_RT_IFLIST2, interface index 0 (all).
    private static readonly int[] RouteMib =
        [RouteConstants.CtlNet, RouteConstants.PfRoute, 0, 0, RouteConstants.NetRtIfList2, 0];

    private readonly int[] _mib;
    private readonly InterfaceTable _table;
    private byte[] _buffer = new byte[16 * 1024];

    public MacNetworkSource()
    {
        var length = Sysctl.Read(InterfaceMib, ref _buffer);
        var format = InterfaceListFormat.InterfaceMib;
        _mib = InterfaceMib;
        if (length <= 0 || !new InterfaceMibReader(_buffer.AsSpan(0, length)).TryReadNext(out _))
        {
            format = InterfaceListFormat.RouteMessages;
            _mib = RouteMib;
            length = Sysctl.Read(RouteMib, ref _buffer);
            if (length < 0)
            {
                throw new InvalidOperationException("sysctl net.link.generic.ifalldata and NET_RT_IFLIST2 failed.");
            }
        }

        _table = new InterfaceTable(format, InterfaceDescriptions.Load);
        _table.Rebuild(_buffer.AsSpan(0, length));
    }

    /// <summary>Which sysctl the counters come from; <see cref="InterfaceListFormat.RouteMessages"/> is coarse.</summary>
    public InterfaceListFormat Format => _table.Format;

    public IReadOnlyList<NetworkInterfaceInfo> Interfaces => _table.Interfaces;

    public NetworkCounterFields SupportedFields =>
        NetworkCounterFields.Bytes | NetworkCounterFields.Packets | NetworkCounterFields.LinkSpeed;

    public DeviceReadStatus Read(Span<NetworkCounters> counters)
    {
        var length = Sysctl.Read(_mib, ref _buffer);
        return length < 0 ? DeviceReadStatus.Failed : _table.Update(_buffer.AsSpan(0, length), counters);
    }
}

/// <summary>User-facing interface names and Wi-Fi detection from SystemConfiguration. Discovery only.</summary>
[SupportedOSPlatform("macos")]
internal static class InterfaceDescriptions
{
    /// <summary>
    /// Describes every interface SystemConfiguration knows (Ethernet, Wi-Fi, Thunderbolt Bridge, …); virtual ones
    /// such as utun or awdl are absent and keep their BSD name.
    /// </summary>
    public static IReadOnlyDictionary<string, InterfaceDescription> Load()
    {
        var result = new Dictionary<string, InterfaceDescription>(StringComparer.Ordinal);
        try
        {
            var all = NativeMethods.SCNetworkInterfaceCopyAll();
            if (all == 0)
            {
                return result;
            }

            try
            {
                var count = NativeMethods.CFArrayGetCount(all);
                for (nint i = 0; i < count; i++)
                {
                    var networkInterface = NativeMethods.CFArrayGetValueAtIndex(all, i);
                    if (CF.ToManagedString(NativeMethods.SCNetworkInterfaceGetBSDName(networkInterface)) is not
                        { } bsdName)
                    {
                        continue;
                    }

                    var type = CF.ToManagedString(NativeMethods.SCNetworkInterfaceGetInterfaceType(networkInterface));
                    var display = CF.ToManagedString(
                        NativeMethods.SCNetworkInterfaceGetLocalizedDisplayName(networkInterface));

                    // kSCNetworkInterfaceTypeIEEE80211 is the CFString "IEEE80211".
                    result[bsdName] = new InterfaceDescription(display, type == "IEEE80211");
                }
            }
            finally
            {
                NativeMethods.CFRelease(all);
            }
        }
#pragma warning disable CA1031 // Names are cosmetic: without SystemConfiguration the BSD name is shown instead.
        catch (Exception)
#pragma warning restore CA1031
        {
            result.Clear();
        }

        return result;
    }
}
