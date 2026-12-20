namespace Helm.Ipc.Server;

/// <summary>How a <see cref="CollectorServer"/> listens and what it allows.</summary>
public sealed class CollectorServerOptions
{
    /// <summary>Absolute socket path; see <see cref="CollectorPaths"/>.</summary>
    public required string SocketPath { get; init; }

    /// <summary>How the collector was started, for the status bar: <c>service</c>, <c>session</c>, <c>child</c>, <c>foreground</c>.</summary>
    public string Role { get; init; } = "foreground";

    /// <summary>
    /// The system service: the socket is reachable by the <c>helm</c> group (Unix) or by authenticated users
    /// (Windows) instead of only the owner.
    /// </summary>
    public bool SystemWide { get; init; }

    /// <summary>
    /// Whether clients may change settings and modules and act on processes. A system service refuses by default:
    /// any local user may connect to it, and the collector may run elevated.
    /// </summary>
    public bool AcceptChanges { get; init; } = true;

    /// <summary>
    /// Whether the collector runs with administrator (root) rights. A <see cref="SystemWide"/> collector without them
    /// (a Windows service under LocalService) offers no firewall changes: it would need an elevation prompt, and a
    /// service has no desktop to show one on. Default: <see cref="Environment.IsPrivilegedProcess"/>.
    /// </summary>
    public bool IsPrivileged { get; init; } = Environment.IsPrivilegedProcess;

    /// <summary>Further connections are refused with <see cref="Protocol.IpcErrorCode.Busy"/>.</summary>
    public int MaxClients { get; init; } = 16;

    /// <summary>A client whose ordered messages pile up beyond this is disconnected (frames are dropped, not queued).</summary>
    public long MaxQueuedBytesPerClient { get; init; } = 32L << 20;

    /// <summary>Time a new connection has to send its hello.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Most connections that are still in their handshake; further ones are closed at once, so connections that never
    /// say hello cannot pile up (each holds a socket and a small buffer for up to <see cref="HandshakeTimeout"/>).
    /// </summary>
    public int MaxPendingHandshakes { get; init; } = 16;

    /// <summary>
    /// Shortest time between two "that was slow just now" marks of one read-only client (a client of a system
    /// collector that may not change it). Every mark is a stored incident; this keeps one client from flooding them.
    /// </summary>
    public TimeSpan MarkSlowNowInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Most marks one read-only client may record per connection.</summary>
    public int MaxMarksPerClient { get; init; } = 20;

    /// <summary>Most sensor requests one client may hold.</summary>
    public int MaxSensorRequestsPerClient { get; init; } = 4096;

    /// <summary>
    /// Called (on a thread-pool thread, shortly after the reply is queued) when a client asks the collector to restart.
    /// Null: the collector cannot restart itself and says so in its welcome. Never called when
    /// <see cref="AcceptChanges"/> is false.
    /// </summary>
    public Action? RestartRequested { get; init; }

    /// <summary>Receives one line per notable event (connections, errors); null to stay silent.</summary>
    public Action<string>? Log { get; init; }
}
