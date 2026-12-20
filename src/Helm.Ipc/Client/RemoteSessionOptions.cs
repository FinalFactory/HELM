using Helm.Ipc.Security;

namespace Helm.Ipc.Client;

/// <summary>How a <see cref="RemoteSession"/> connects to a collector.</summary>
public sealed class RemoteSessionOptions
{
    /// <summary>Socket of the collector; defaults to the per-user socket (<see cref="CollectorPaths.UserSocket"/>).</summary>
    public string SocketPath { get; init; } = CollectorPaths.UserSocket;

    /// <summary>Name shown in the collector's log.</summary>
    public string ClientName { get; init; } = $"helm (pid {Environment.ProcessId})";

    /// <summary>Time for connect and handshake.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Time a synchronous read (history, statuses, diagnostics) may block the caller, usually the UI thread. On timeout
    /// the caller gets the last known or an empty answer.
    /// </summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Time for changes (apply settings or modules, process actions), which may touch files or the OS.</summary>
    public TimeSpan ActionTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>First wait before reconnecting after the collector went away; doubles up to 5 s.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Reconnect automatically when the collector restarts.</summary>
    public bool Reconnect { get; init; } = true;

    /// <summary>Whether a window is visible at start (fast sampling); see <c>IHelmSession.SetInteractive</c>.</summary>
    public bool Interactive { get; init; } = true;

    /// <summary>Subscribe to process lists (pushed when they change).</summary>
    public bool SubscribeProcesses { get; init; } = true;

    /// <summary>
    /// When set, the session only talks to a collector that passes <see cref="CollectorIdentity"/> for this scope:
    /// checked before every connect and reconnect (socket owner and directory permissions) and on every welcome
    /// (role). A collector that fails is treated like one that does not answer, with the reason as the error. Null
    /// (the default) skips the check, for tests and explicit <c>--socket</c> paths the user chose.
    /// </summary>
    public CollectorScope? ExpectedScope { get; init; }

    /// <summary>Wall clock for "now" in history requests; the collector's clock in tests.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
