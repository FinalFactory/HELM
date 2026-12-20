using System.Net;

namespace Helm.Core.Network;

// Network activity (Analyze → Network): which application talks to whom, how much, and what the firewall does about
// it. All optional platform features; called on demand or at a slow cadence, may allocate, thread-safe.

public enum TransportProtocol : byte
{
    Tcp,
    Udp,
}

public enum ConnectionState : byte
{
    Unknown,
    Listen,
    SynSent,
    SynReceived,
    Established,
    FinWait1,
    FinWait2,
    CloseWait,
    Closing,
    LastAck,
    TimeWait,
    Closed,

    /// <summary>A UDP socket (bound; UDP has no connection state).</summary>
    Bound,
}

/// <param name="Protocol">TCP or UDP.</param>
/// <param name="Local">Local address and port.</param>
/// <param name="Remote">Remote address and port; null for listening TCP and unconnected UDP sockets.</param>
/// <param name="State">TCP state, or <see cref="ConnectionState.Bound"/> for UDP.</param>
/// <param name="ProcessId">Owning process, or 0 when the OS does not say (other users' sockets without root).</param>
/// <param name="ReceivedBytes">Bytes received on this connection so far, or null when the OS does not track it here.</param>
/// <param name="SentBytes">Bytes sent on this connection so far, or null.</param>
public sealed record NetworkConnection(TransportProtocol Protocol, IPEndPoint Local, IPEndPoint? Remote,
    ConnectionState State, int ProcessId, ulong? ReceivedBytes = null, ulong? SentBytes = null);

/// <summary>Lists current sockets with their owning process (Windows GetExtendedTcpTable, Linux sock_diag, macOS proc_pidfdinfo).</summary>
public interface INetworkConnectionSource
{
    IReadOnlyList<NetworkConnection> GetConnections();
}

public enum FirewallDirection : byte
{
    Inbound,
    Outbound,
}

public enum FirewallAction : byte
{
    Allow,
    Block,
}

/// <param name="Id">Stable id to remove the rule with (Windows rule key, nft handle).</param>
/// <param name="Name">Display name.</param>
/// <param name="Enabled">Whether the rule is active.</param>
/// <param name="Direction">Inbound or outbound.</param>
/// <param name="Action">Allow or block.</param>
/// <param name="Program">Executable the rule applies to, or null for all programs.</param>
/// <param name="Protocol">Protocol text ("TCP", "UDP", "Any"), or null.</param>
/// <param name="LocalPorts">Local ports text, or null.</param>
/// <param name="RemoteAddresses">Remote addresses text, or null.</param>
/// <param name="CreatedByHelm">True for rules HELM created (they carry HELM's group/comment), so HELM can remove them.</param>
public sealed record FirewallRule(string Id, string Name, bool Enabled, FirewallDirection Direction,
    FirewallAction Action, string? Program, string? Protocol, string? LocalPorts, string? RemoteAddresses,
    bool CreatedByHelm);

/// <param name="Time">When the connection was blocked.</param>
/// <param name="Direction">Inbound or outbound.</param>
/// <param name="Protocol">Protocol.</param>
/// <param name="Local">Local endpoint, or null.</param>
/// <param name="Remote">Remote endpoint, or null.</param>
/// <param name="ProcessId">Process id, or 0 when unknown.</param>
/// <param name="Program">Program path as the firewall logged it, or null.</param>
public sealed record BlockedConnection(DateTimeOffset Time, FirewallDirection Direction, TransportProtocol Protocol,
    IPEndPoint? Local, IPEndPoint? Remote, int ProcessId, string? Program);

/// <param name="Name">"Windows Defender Firewall", "nftables", "ufw", "macOS Application Firewall".</param>
/// <param name="Enabled">Whether it filters at all (any profile on), or null when unknown.</param>
/// <param name="CanModify">Whether HELM can add/remove rules from here (may involve an elevation prompt).</param>
/// <param name="CanListBlocked">Whether blocked connections can be listed (Windows needs elevation and auditing).</param>
/// <param name="Notes">What is limited and why ("Listing blocked connections needs HELM running as administrator").</param>
public sealed record FirewallInfo(string Name, bool? Enabled, bool CanModify, bool CanListBlocked,
    IReadOnlyList<string> Notes);

/// <summary>
/// The OS firewall. Reading rules usually works without elevation; changing rules needs it. An implementation may ask
/// for elevation itself (Windows: a UAC prompt for the one command), so modifying calls can block until the user
/// answers: never call them on the UI thread.
/// </summary>
public interface IFirewall
{
    FirewallInfo GetInfo();

    IReadOnlyList<FirewallRule> GetRules();

    /// <summary>Recently blocked connections, newest first; empty when not available (see <see cref="FirewallInfo.CanListBlocked"/>).</summary>
    IReadOnlyList<BlockedConnection> GetBlockedConnections(DateTimeOffset since);

    /// <summary>Adds a HELM rule that blocks <paramref name="program"/> in <paramref name="direction"/>.</summary>
    bool TryBlockProgram(string program, FirewallDirection direction, out string? failure);

    /// <summary>Removes a rule HELM created.</summary>
    bool TryRemoveRule(string id, out string? failure);
}
