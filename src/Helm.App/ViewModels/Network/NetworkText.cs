using System.Globalization;
using System.Net;
using Helm.Core.Network;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Network;

/// <summary>How the network activity views print sockets, states and directions. One place, so every table agrees.</summary>
public static class NetworkText
{
    /// <summary>"192.168.1.10:51204", "[2001:db8::1]:443"; IPv4-mapped IPv6 addresses as IPv4.</summary>
    public static string Endpoint(IPEndPoint? endpoint) => endpoint is null
        ? SensorFormatter.NotAvailable
        : Endpoint(endpoint.Address, endpoint.Port);

    public static string Endpoint(IPAddress address, int port)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var text = address.ToString();
        var portText = port.ToString(CultureInfo.InvariantCulture);
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? "[" + text + "]:" + portText
            : text + ":" + portText;
    }

    /// <summary>A remote address as the connection log keeps it (text) with its port.</summary>
    public static string Endpoint(string address, int port) =>
        IPAddress.TryParse(address, out var parsed)
            ? Endpoint(parsed, port)
            : address + ":" + port.ToString(CultureInfo.InvariantCulture);

    public static string Protocol(TransportProtocol protocol) => protocol == TransportProtocol.Udp ? "UDP" : "TCP";

    /// <summary>"established", "listening", "syn sent", … ; UDP sockets are "bound".</summary>
    public static string State(ConnectionState state) => state switch
    {
        ConnectionState.Listen => "listening",
        ConnectionState.SynSent => "syn sent",
        ConnectionState.SynReceived => "syn received",
        ConnectionState.Established => "established",
        ConnectionState.FinWait1 => "fin wait 1",
        ConnectionState.FinWait2 => "fin wait 2",
        ConnectionState.CloseWait => "close wait",
        ConnectionState.Closing => "closing",
        ConnectionState.LastAck => "last ack",
        ConnectionState.TimeWait => "time wait",
        ConnectionState.Closed => "closed",
        ConnectionState.Bound => "bound",
        _ => "unknown",
    };

    /// <summary>The order of the STATE column: open connections first, then listeners, then closing ones.</summary>
    public static int StateRank(ConnectionState state) => state switch
    {
        ConnectionState.Established => 0,
        ConnectionState.SynSent or ConnectionState.SynReceived => 1,
        ConnectionState.Listen => 2,
        ConnectionState.Bound => 3,
        ConnectionState.Unknown => 5,
        _ => 4,
    };

    public static string Direction(FirewallDirection direction) =>
        direction == FirewallDirection.Inbound ? "inbound" : "outbound";

    /// <summary>
    /// Whether a socket waits for others to connect: a listening TCP socket, or a UDP socket bound to a fixed
    /// (non-ephemeral) port without a remote end.
    /// </summary>
    public static bool IsListening(NetworkConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.State == ConnectionState.Listen ||
            (connection.Protocol == TransportProtocol.Udp && connection.Remote is null && connection.Local.Port is > 0 and < 49152);
    }
}
