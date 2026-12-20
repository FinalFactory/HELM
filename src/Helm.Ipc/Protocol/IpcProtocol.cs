namespace Helm.Ipc.Protocol;

/// <summary>
/// Constants of the collector protocol (docs/collector.md). Every message is one frame:
/// <c>u32 length | u16 type | u32 correlation id | payload</c>, little-endian, where <c>length</c> counts the bytes
/// after itself. Requests carry a non-zero correlation id that the reply repeats; pushes and commands use 0.
/// </summary>
public static class IpcProtocol
{
    /// <summary>"HELM" in little-endian, the first field of <see cref="MessageType.Hello"/>.</summary>
    public const uint Magic = 0x4D4C4548;

    /// <summary>Oldest protocol version this build speaks.</summary>
    public const ushort MinVersion = 1;

    /// <summary>Newest protocol version this build speaks.</summary>
    public const ushort MaxVersion = 1;

    /// <summary>Length field plus type plus correlation id.</summary>
    public const int HeaderBytes = 10;

    /// <summary>Bytes after the length field that every frame has (type and correlation id).</summary>
    public const int MinimumLength = HeaderBytes - sizeof(uint);

    /// <summary>
    /// Largest frame a client may send. The biggest legitimate client message is a settings file (a few KiB); a
    /// garbled length must not make the collector allocate.
    /// </summary>
    public const int MaxClientMessageBytes = 4 << 20;

    /// <summary>
    /// Largest first frame (the hello) a connection may send before it is registered. Unauthenticated connections
    /// must not make the collector hold large buffers; the full <see cref="MaxClientMessageBytes"/> applies after the
    /// handshake.
    /// </summary>
    public const int MaxHelloBytes = 4 << 10;

    /// <summary>Largest frame the collector sends (a process list of a few thousand processes is ~2 MiB).</summary>
    public const int MaxServerMessageBytes = 64 << 20;

    /// <summary>Longest string accepted anywhere in a message, in UTF-8 bytes.</summary>
    public const int MaxStringBytes = 1 << 20;

    /// <summary>Most items in any list (sensors, processes, history points).</summary>
    public const int MaxListItems = 1 << 20;

    /// <summary>
    /// Most history points one <c>HistoryRead</c> or <c>ProcessHistoryRead</c> request may ask for, over all its
    /// entries: about 9 MB of reply (34 bytes per point), well inside a client's 32 MiB queue and a 64 MiB frame. The
    /// collector answers a larger request with an error, not by closing the connection; clients split larger reads.
    /// </summary>
    public const int MaxHistoryPointsPerRequest = 1 << 18;

    /// <summary>Set on the type of a reply: <c>reply type = request type | ReplyFlag</c>.</summary>
    public const ushort ReplyFlag = 0x8000;

    public static MessageType ReplyTo(MessageType request) => (MessageType)((ushort)request | ReplyFlag);

    public static bool IsReply(MessageType type) => ((ushort)type & ReplyFlag) != 0;

    public static MessageType RequestOf(MessageType reply) => (MessageType)((ushort)reply & ~ReplyFlag);
}

/// <summary>
/// Message types of protocol version 1. Values are part of the wire format: append only, never renumber.
/// </summary>
public enum MessageType : ushort
{
    /// <summary>Client → collector, first message: magic, version range, client name, flags.</summary>
    Hello = 1,

    /// <summary>Collector → client, answer to <see cref="Hello"/>: chosen version and collector facts.</summary>
    Welcome = 2,

    /// <summary>Failure: a reply to a request (correlation id set) or a fatal error before the collector hangs up.</summary>
    Error = 3,

    // ---- Pushes (collector → client). The same types work as requests with an empty payload. ----------------

    /// <summary>Components and sensors; sent on connect and on every catalog version change.</summary>
    Catalog = 10,

    /// <summary>One tick: catalog version, sequence, time, one float64 per sensor.</summary>
    Frame = 11,

    /// <summary>The process list, when it changed.</summary>
    Processes = 12,

    /// <summary>The settings file content (TOML); sent on connect and after every change.</summary>
    Settings = 13,

    /// <summary>Module states; sent on connect and before every <see cref="Settings"/> push.</summary>
    Modules = 14,

    /// <summary>Alert list, with the event that changed it when there is one.</summary>
    Alerts = 15,

    /// <summary>Incident list, with the incident that was just recorded when there is one.</summary>
    Incidents = 16,

    // ---- Requests (client → collector, correlation id set, answered with type | ReplyFlag). -------------------

    /// <summary>A batch of history reads; each entry also says whether the sensor has history.</summary>
    HistoryRead = 20,

    HistoryRange = 21,
    ProcessTop = 22,
    ProcessHistoryRead = 23,
    ProviderStatuses = 24,
    Statistics = 25,
    Diagnostics = 26,
    ResourceUsage = 27,
    ApplyModules = 28,
    ApplySettings = 29,
    TerminateProcess = 30,
    SetProcessPriority = 31,

    /// <summary>"That was slow just now": records an incident; answered with it (or none).</summary>
    MarkSlowNow = 32,

    /// <summary>System services, or none when the platform cannot list them.</summary>
    Services = 33,

    /// <summary>Starts or stops a service: name and start flag → succeeded, failure.</summary>
    ControlService = 34,

    /// <summary>Programs that start at login, or none.</summary>
    StartupItems = 35,

    /// <summary>Logged-on users, or none.</summary>
    UserSessions = 36,

    /// <summary>
    /// Asks the collector to restart (to release a native module's memory). Answered before it stops; the client
    /// reconnects to the new process.
    /// </summary>
    RestartCollector = 37,

    // ---- Network activity and firewall (appended; an older collector answers Error/Unsupported). ---------------

    /// <summary>Current sockets with their owning process, or none when the platform cannot list them.</summary>
    Connections = 50,

    /// <summary>Whether per-application traffic is measured, and the tiers of its history.</summary>
    NetworkActivityInfo = 51,

    /// <summary>Applications active since a time, busiest first.</summary>
    NetworkApps = 52,

    /// <summary>Remote endpoints seen since a time, optionally for one application.</summary>
    ConnectionLog = 53,

    /// <summary>
    /// A batch of traffic history reads, encoded like <see cref="HistoryRead"/>; each id is <c>rx|</c> or <c>tx|</c>
    /// followed by the application key.
    /// </summary>
    NetworkTrafficRead = 54,

    /// <summary>The OS firewall as the collector sees it, or none; <c>can modify</c> is false for clients that may not change it.</summary>
    Firewall = 55,

    /// <summary>Firewall rules, or none.</summary>
    FirewallRules = 56,

    /// <summary>Recently blocked connections since a time, or none.</summary>
    BlockedConnections = 57,

    /// <summary>Blocks a program: path and direction → succeeded, failure. Needs the same authorization as service control.</summary>
    BlockProgram = 58,

    /// <summary>Removes a rule HELM created: id → succeeded, failure. Needs the same authorization as service control.</summary>
    RemoveFirewallRule = 59,

    // ---- Commands (client → collector, no reply). --------------------------------------------------------------

    RequestSensor = 40,
    ReleaseSensor = 41,
    SetInteractive = 42,
    SampleNow = 43,
    SetProcessesVisible = 44,
}

/// <summary>Why a request failed (<see cref="MessageType.Error"/>).</summary>
public enum IpcErrorCode : ushort
{
    /// <summary>The message type is unknown or not valid in this state.</summary>
    Unsupported = 1,

    /// <summary>The collector does not accept this from clients (a system service refuses changes).</summary>
    Refused = 2,

    /// <summary>The collector tried and failed.</summary>
    Failed = 3,

    /// <summary>No common protocol version.</summary>
    VersionMismatch = 4,

    /// <summary>Too many clients.</summary>
    Busy = 5,

    /// <summary>The message could not be decoded.</summary>
    Malformed = 6,
}

/// <summary>What a collector offers beyond protocol version 1's basics; appended to <see cref="MessageType.Welcome"/>.</summary>
[Flags]
public enum CollectorCapabilities : uint
{
    None = 0,

    /// <summary>The platform can start and stop services, and the collector accepts it from clients.</summary>
    ServiceControl = 1,

    /// <summary>The collector can restart itself (<see cref="MessageType.RestartCollector"/>).</summary>
    Restart = 2,
}

/// <summary>Flags of <see cref="MessageType.Hello"/>.</summary>
[Flags]
public enum HelloOptions : uint
{
    None = 0,

    /// <summary>Push <see cref="MessageType.Processes"/> to this client.</summary>
    SubscribeProcesses = 1,
}

/// <summary>A message broke the protocol: bad length, value out of range, truncated payload. The connection is closed.</summary>
public sealed class ProtocolException : Exception
{
    public ProtocolException()
    {
    }

    public ProtocolException(string message) : base(message)
    {
    }

    public ProtocolException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
