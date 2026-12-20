using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.SystemInfo;
using Helm.Runtime.Settings;

namespace Helm.Runtime;

/// <summary>
/// Everything the UI needs from the collector, behind one interface. The UI depends only on this: an in-process
/// implementation (<c>LocalSession</c>) runs the engine inside the app; a remote one talks to the collector
/// process over IPC. Fakes make every view testable without an OS.
/// </summary>
/// <remarks>
/// Thread-safety: all members are thread-safe. Events are raised on a background thread; UI code marshals to its
/// own thread. Snapshots returned by properties are immutable.
/// </remarks>
public interface IHelmSession : IDisposable
{
    /// <summary><c>windows</c>, <c>linux</c>, <c>macos</c>.</summary>
    string PlatformName { get; }

    /// <summary>Host facts, or null when the platform offers none.</summary>
    IHostInfo? Host { get; }

    /// <summary>What runs the collector and with which rights (status bar: "collector: in-process · not elevated").</summary>
    CollectorInfo Collector { get; }

    /// <summary>Latest values of all sensors.</summary>
    SensorSnapshot Latest { get; }

    /// <summary>Raised after every tick, when <see cref="Latest"/> has new values.</summary>
    event Action? SampleArrived;

    /// <summary>Tiered history of every sensor (an empty reader when history is off).</summary>
    IHistoryReader History { get; }

    /// <summary>Latest process list (empty until the first process sample).</summary>
    ProcessSnapshot Processes { get; }

    /// <summary>Raised when <see cref="Processes"/> was replaced.</summary>
    event Action? ProcessesUpdated;

    /// <summary>History of the busiest processes (empty when per-process history is off).</summary>
    IProcessHistory ProcessHistory { get; }

    /// <summary>
    /// Set while a view shows the process list: processes are then read at the fast process interval. Otherwise only
    /// the background top-N history reads them, at the slow interval.
    /// </summary>
    bool ProcessesVisible { get; set; }

    /// <summary>Process actions, or null when the platform offers none.</summary>
    IProcessControl? ProcessControl { get; }

    /// <summary>Keeps an on-demand sensor sampled until the token is disposed.</summary>
    IDisposable RequestSensor(SensorId sensor);

    /// <summary>True while a window is visible: fast sampling. False: slow background sampling.</summary>
    void SetInteractive(bool interactive);

    /// <summary>Takes a sample now ("that was slow just now").</summary>
    void SampleNow();

    IReadOnlyList<ProviderStatus> GetProviderStatuses();

    SamplerStatistics GetStatistics();

    /// <summary>Platform and module messages: what is missing and why.</summary>
    IReadOnlyList<string> Diagnostics { get; }

    /// <summary>What the collector itself costs (spec section 10, self-accounting).</summary>
    ResourceUsage GetResourceUsage();

    /// <summary>All modules with their current state, in provider order.</summary>
    IReadOnlyList<ModuleState> Modules { get; }

    /// <summary>
    /// Switches modules on or off now (Settings → Modules → Apply) and persists the choice. Modules switched on start
    /// sampling at the next tick; modules switched off stop at once. For a module with
    /// <see cref="ModuleInfo.RequiresRestartToUnload"/> that was loaded, the result recommends a restart to release
    /// the rest of its cost.
    /// </summary>
    ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled);

    /// <summary>A copy of the current settings.</summary>
    HelmSettings Settings { get; }

    /// <summary>Raised after settings changed (from the UI or because the file was edited by hand).</summary>
    event Action? SettingsChanged;

    /// <summary>Validates, applies what can be applied live, and saves.</summary>
    SettingsApplyResult ApplySettings(HelmSettings settings);

    /// <summary>Alerts that are firing now and those that ended recently, newest first.</summary>
    IReadOnlyList<AlertEvent> Alerts { get; }

    /// <summary>Raised when an alert starts or ends.</summary>
    event Action<AlertEvent>? AlertChanged;

    // Members below have defaults meaning "not supported", so a session (or a test fake) only implements what it
    // offers. Callers must handle null / false / empty.

    /// <summary>
    /// False while an in-process session's platform is still starting (the first frame must not wait for it).
    /// Members documented as blocking (<see cref="Host"/>, <see cref="Modules"/>, <see cref="Incidents"/>, …) wait
    /// until it is true; UI code reads them only once it is, typically after the first <see cref="SampleArrived"/>.
    /// </summary>
    bool IsReady => true;

    /// <summary>
    /// Whether the session is connected to its collector. Always true in-process; a remote session is false while
    /// the collector is gone (values are then unavailable, never stale).
    /// </summary>
    bool IsConnected => true;

    /// <summary>Raised with the new state when <see cref="IsConnected"/> changes.</summary>
    event Action<bool>? ConnectionChanged
    {
        add { }
        remove { }
    }

    /// <summary>
    /// System services, or null when they cannot be listed: the platform has no service list, or the service manager
    /// could not be queried (then <see cref="ServicesUnavailableReason"/> says why).
    /// </summary>
    IReadOnlyList<ServiceInfo>? GetServices() => null;

    /// <summary>
    /// Why the last <see cref="GetServices"/> returned null although the platform can list services (the service
    /// manager's message, for example "Access is denied." or "collector: disconnected"), or null when the last call
    /// succeeded, nothing was asked yet, or the platform has no service list at all.
    /// </summary>
    string? ServicesUnavailableReason => null;

    /// <summary>Whether <see cref="TryControlService"/> can work at all (it may still fail without elevation).</summary>
    bool CanControlServices => false;

    /// <summary>Starts (<paramref name="start"/> true) or stops a service.</summary>
    bool TryControlService(string name, bool start, out string? failure)
    {
        failure = "Services cannot be controlled here.";
        return false;
    }

    /// <summary>Programs that start at login, or null when the platform cannot list them.</summary>
    IReadOnlyList<StartupItem>? GetStartupItems() => null;

    /// <summary>Logged-on users, or null when the platform cannot list them.</summary>
    IReadOnlyList<UserSession>? GetUserSessions() => null;

    /// <summary>Recorded "it felt slow" moments, newest first (spec section 12).</summary>
    IReadOnlyList<Incident> Incidents => [];

    /// <summary>Raised when an incident was recorded.</summary>
    event Action<Incident>? IncidentRecorded
    {
        add { }
        remove { }
    }

    /// <summary>"That was slow just now": records an incident from the last seconds of data, or null when unsupported.</summary>
    Incident? MarkSlowNow() => null;

    /// <summary>Current sockets with their owning process, or null when the platform cannot list them.</summary>
    IReadOnlyList<NetworkConnection>? GetConnections() => null;

    /// <summary>Network activity history (apps, traffic, remote endpoints); empty when not recorded.</summary>
    INetworkActivity NetworkActivity => EmptyNetworkActivity.Instance;

    /// <summary>The OS firewall as HELM sees it, or null when HELM has no access to it on this platform.</summary>
    FirewallInfo? GetFirewall() => null;

    /// <summary>Firewall rules, or null when they cannot be read.</summary>
    IReadOnlyList<FirewallRule>? GetFirewallRules() => null;

    /// <summary>Recently blocked connections, newest first, or null when they cannot be listed.</summary>
    IReadOnlyList<BlockedConnection>? GetBlockedConnections(DateTimeOffset since) => null;

    /// <summary>Blocks a program in the firewall (may show an elevation prompt; call off the UI thread).</summary>
    bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        failure = "The firewall cannot be changed from here.";
        return false;
    }

    /// <summary>Removes a firewall rule HELM created (may show an elevation prompt; call off the UI thread).</summary>
    bool TryRemoveFirewallRule(string id, out string? failure)
    {
        failure = "The firewall cannot be changed from here.";
        return false;
    }

    /// <summary>
    /// Whether <see cref="RestartCollector"/> restarts a separate collector process (so a native module's memory is
    /// released without restarting the app).
    /// </summary>
    bool CanRestartCollector => false;

    /// <summary>Asks the collector process to restart; the session reconnects by itself.</summary>
    /// <remarks>Fire and forget; <see cref="TryRestartCollector"/> reports whether the collector agreed.</remarks>
    void RestartCollector()
    {
    }

    /// <summary>
    /// Asks the collector process to restart and waits for its answer. True when it agreed (it then restarts and the
    /// session reconnects by itself); false with the collector's refusal reason (or why it could not be asked)
    /// otherwise.
    /// </summary>
    bool TryRestartCollector(out string? failure)
    {
        failure = "The collector cannot be restarted from here.";
        return false;
    }
}

public enum CollectorKind
{
    /// <summary>The engine runs inside the UI process.</summary>
    InProcess,

    /// <summary>A separate collector process (with the UI, at login, or as a system service).</summary>
    Remote,

    /// <summary>Synthetic data for previews and tests.</summary>
    Demo,
}

/// <param name="Kind">Where the collector runs.</param>
/// <param name="IsElevated">Whether it runs with administrator / root rights (more sensors, process details).</param>
/// <param name="Description">Short text for the status bar, for example "in-process" or "service (pid 4120)".</param>
public sealed record CollectorInfo(CollectorKind Kind, bool IsElevated, string Description);

/// <param name="Info">The module.</param>
/// <param name="Enabled">Switched on in the settings.</param>
/// <param name="Loaded">Its providers are running now.</param>
/// <param name="RestartPending">
/// Switched off after it was loaded, and part of its cost (a native library) stays until HELM restarts.
/// </param>
/// <param name="ProviderNames">Names of its running providers, to match <see cref="ProviderStatus"/>.</param>
public sealed record ModuleState(ModuleInfo Info, bool Enabled, bool Loaded, bool RestartPending,
    IReadOnlyList<string> ProviderNames);

/// <param name="RestartRecommended">Some cost is only released by a restart ("Restart and apply").</param>
/// <param name="Messages">What happened, for the UI.</param>
public sealed record ModuleApplyResult(bool RestartRecommended, IReadOnlyList<string> Messages);

/// <param name="Errors">Validation errors; when not empty nothing was applied.</param>
/// <param name="RestartRequired">Settings that only take effect after a restart (for example the history file location).</param>
public sealed record SettingsApplyResult(IReadOnlyList<string> Errors, IReadOnlyList<string> RestartRequired)
{
    public bool Succeeded => Errors.Count == 0;
}

/// <param name="CpuPercentOfOneCore">Average CPU of the collector over the last minute, in percent of one core.</param>
/// <param name="PrivateBytes">Private memory of the collector process.</param>
/// <param name="WorkingSetBytes">Resident memory of the collector process.</param>
/// <param name="HistoryFileBytes">Size of the history on disk.</param>
/// <param name="AverageTick">Average time per sampling tick.</param>
public sealed record ResourceUsage(double CpuPercentOfOneCore, ulong PrivateBytes, ulong WorkingSetBytes,
    ulong HistoryFileBytes, TimeSpan AverageTick);

/// <param name="RuleId">The rule that fired.</param>
/// <param name="RuleName">Its display name.</param>
/// <param name="Sensor">The sensor that crossed the threshold.</param>
/// <param name="Value">The value when the alert started (or ended).</param>
/// <param name="Started">When the condition had held for the rule's duration.</param>
/// <param name="Ended">When the condition stopped holding, or null while firing.</param>
/// <param name="Severity">The rule's severity.</param>
public sealed record AlertEvent(string RuleId, string RuleName, SensorId Sensor, double Value, DateTimeOffset Started,
    DateTimeOffset? Ended, AlertSeverity Severity = AlertSeverity.Warning)
{
    public bool IsActive => Ended is null;
}
