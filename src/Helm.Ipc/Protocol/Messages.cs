using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.Ipc.Protocol;

/// <summary>First message of a client.</summary>
/// <param name="MinVersion">Oldest protocol version the client speaks.</param>
/// <param name="MaxVersion">Newest protocol version the client speaks.</param>
/// <param name="ClientName">For the collector log ("helm 1.0 (pid 812)").</param>
/// <param name="Flags">Subscriptions.</param>
public sealed record HelloMessage(ushort MinVersion, ushort MaxVersion, string ClientName, HelloOptions Flags);

/// <summary>The collector's answer to <see cref="HelloMessage"/>.</summary>
/// <param name="Version">The protocol version both sides use from now on.</param>
/// <param name="IsElevated">The collector runs as administrator / root.</param>
/// <param name="Role">How it was started: <c>service</c>, <c>session</c>, <c>child</c> or <c>foreground</c>.</param>
/// <param name="ProcessId">Its process id, for the status bar.</param>
/// <param name="PlatformName"><c>windows</c>, <c>linux</c>, <c>macos</c>.</param>
/// <param name="Host">Host facts, or null.</param>
/// <param name="Tiers">History tiers, finest first; empty when history is off.</param>
/// <param name="HasProcessControl">The platform offers process actions.</param>
/// <param name="AcceptsChanges">
/// False when the collector refuses settings, module and process changes from clients (a system service).
/// </param>
/// <param name="Capabilities">Optional features (appended field; an older collector sends none).</param>
public sealed record WelcomeMessage(ushort Version, bool IsElevated, string Role, int ProcessId, string PlatformName,
    RemoteHostInfo? Host, IReadOnlyList<HistoryTier> Tiers, bool HasProcessControl, bool AcceptsChanges,
    CollectorCapabilities Capabilities = CollectorCapabilities.None);

/// <summary>Host facts as the collector reported them.</summary>
public sealed record RemoteHostInfo(string HostName, string OsName, string OsVersion, DateTimeOffset? BootTime)
    : IHostInfo;

public sealed record ErrorMessage(IpcErrorCode Code, string Message);

/// <param name="Version">The collector's catalog version; frames name the version they belong to.</param>
public sealed record CatalogMessage(int Version, IReadOnlyList<ComponentData> Components, IReadOnlyList<SensorData> Sensors);

/// <summary>All fields of a <see cref="HardwareComponent"/>.</summary>
public sealed record ComponentData(string Id, ComponentKind Kind, string Name, string? Parent,
    IReadOnlyList<KeyValuePair<string, string>> Properties);

/// <summary>All fields of a <see cref="SensorDescriptor"/>; the index is the position in the catalog.</summary>
public sealed record SensorData(string Id, string Name, SensorKind Kind, SensorRole Role, SensorCost Cost,
    string Component, string Provider);

/// <param name="CatalogVersion">Version of the catalog that describes <paramref name="Values"/>.</param>
/// <param name="Sequence">The collector's tick counter.</param>
/// <param name="Time">Wall-clock time of the tick.</param>
/// <param name="Values">One value per sensor in catalog order; NaN is unavailable.</param>
public sealed record FrameMessage(int CatalogVersion, long Sequence, DateTimeOffset Time, double[] Values);

/// <param name="Changed">The alert that started or ended, or null when only the list is sent (on connect).</param>
/// <param name="Alerts">All current and recently ended alerts, newest first.</param>
public sealed record AlertsMessage(AlertEvent? Changed, IReadOnlyList<AlertEvent> Alerts);

/// <summary>One entry of a <see cref="MessageType.HistoryRead"/> batch; see <see cref="IHistoryReader.Read"/>.</summary>
/// <param name="MaxPoints">Destination size; 0 only asks whether the sensor has history.</param>
public sealed record HistoryReadEntry(SensorId Sensor, DateTimeOffset Oldest, DateTimeOffset Newest, TimeSpan Resolution,
    int MaxPoints);

/// <param name="Contains">Whether the sensor has history at all (<see cref="IHistoryReader.Contains"/>).</param>
/// <param name="Points">The points read, oldest first.</param>
public sealed record HistoryReadResult(bool Contains, HistoryPoint[] Points);

/// <summary>A history range, or null values when the sensor has none.</summary>
public sealed record HistoryRangeResult((DateTimeOffset Oldest, DateTimeOffset Newest)? Range);

public sealed record ProcessTopRequest(DateTimeOffset Moment, int Count);

public sealed record ProcessHistoryReadRequest(string GroupKey, ProcessMetric Metric, DateTimeOffset Oldest,
    DateTimeOffset Newest, TimeSpan Resolution, int MaxPoints);

/// <summary>A process action (<see cref="MessageType.TerminateProcess"/>, <see cref="MessageType.SetProcessPriority"/>).</summary>
public sealed record ProcessActionRequest(int ProcessId, long StartTimeTicks, ProcessPriority Priority);

public sealed record ProcessActionResult(bool Succeeded, string? Failure);

public sealed record SensorRequestMessage(uint Token, SensorId Sensor);

/// <param name="Changed">The incident just recorded, or null when only the list is sent (on connect).</param>
/// <param name="Incidents">All kept incidents, newest first.</param>
public sealed record IncidentsMessage(Incident? Changed, IReadOnlyList<Incident> Incidents);

/// <summary>A <see cref="MessageType.ControlService"/> request.</summary>
public sealed record ServiceControlRequest(string Name, bool Start);

/// <summary>The answer to <see cref="MessageType.NetworkActivityInfo"/>.</summary>
/// <param name="MeasuresTraffic">Whether per-application traffic is measured (<c>INetworkActivity.MeasuresTraffic</c>).</param>
/// <param name="Tiers">Tiers of the traffic history, finest first; empty when nothing is recorded.</param>
public sealed record NetworkActivityInfoMessage(bool MeasuresTraffic, IReadOnlyList<HistoryTier> Tiers);

/// <summary>A <see cref="MessageType.ConnectionLog"/> request.</summary>
/// <param name="Since">Oldest last-seen time.</param>
/// <param name="AppKey">One application, or null for all.</param>
public sealed record ConnectionLogRequest(DateTimeOffset Since, string? AppKey);

/// <summary>A <see cref="MessageType.BlockProgram"/> request.</summary>
public sealed record BlockProgramRequest(string Program, FirewallDirection Direction);
