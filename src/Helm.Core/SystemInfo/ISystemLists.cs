namespace Helm.Core.SystemInfo;

// Platform features for the System views (Services, Startup, Users). Each is optional: a platform registers what it
// can list, and the UI explains what is missing. Calls happen on demand (a page is open), may take a few
// milliseconds, may allocate, and are thread-safe.

public enum ServiceState : byte
{
    Unknown,
    Stopped,
    Starting,
    Running,
    Stopping,
    Paused,
    Failed,

    /// <summary>Asked to pause and not yet paused (Windows SERVICE_PAUSE_PENDING). Appended: members are persisted on the wire.</summary>
    Pausing,
}

public enum ServiceStartMode : byte
{
    Unknown,

    /// <summary>Starts at boot (Windows Automatic, systemd enabled/WantedBy, launchd RunAtLoad).</summary>
    Automatic,

    /// <summary>Windows "Automatic (Delayed Start)".</summary>
    AutomaticDelayed,

    /// <summary>Starts when asked (Windows Manual, systemd static or on-demand units, launchd on demand).</summary>
    Manual,

    Disabled,

    /// <summary>
    /// Windows "Manual (Trigger Start)": starts when a trigger fires (a device arrives, a network comes up, …).
    /// Appended: members travel over IPC by value.
    /// </summary>
    TriggerStart,
}

/// <param name="Name">Service key ("wuauserv", "sshd.service", "com.apple.backupd").</param>
/// <param name="DisplayName">Display name; the key when the OS has none.</param>
/// <param name="Description">Description, or null.</param>
/// <param name="State">Current state.</param>
/// <param name="StartMode">How it starts.</param>
/// <param name="ProcessId">Main process id while running, or null.</param>
/// <param name="Account">Account it runs as, or null.</param>
/// <param name="ExecutablePath">Binary or command line, or null.</param>
public sealed record ServiceInfo(string Name, string DisplayName, string? Description, ServiceState State,
    ServiceStartMode StartMode, int? ProcessId, string? Account, string? ExecutablePath);

/// <summary>Lists system services (Windows services, systemd units, launchd jobs).</summary>
public interface IServiceList
{
    /// <summary>All services the current user may see. Never throws for permissions; inaccessible fields are null.</summary>
    /// <exception cref="IOException">
    /// The service manager itself cannot be queried (not reachable, refused the whole list). The message is the
    /// service manager's, readable for the UI; sessions catch it and report it through
    /// <c>IHelmSession.ServicesUnavailableReason</c> instead of an empty list.
    /// </exception>
    IReadOnlyList<ServiceInfo> GetServices();
}

/// <summary>Starts and stops services. Usually needs elevation; failures return the OS message.</summary>
public interface IServiceControl
{
    bool TryStart(string name, out string? failure);

    bool TryStop(string name, out string? failure);
}

public enum StartupScope : byte
{
    /// <summary>Only for the current user.</summary>
    User,

    /// <summary>For every user of the machine.</summary>
    Machine,
}

/// <param name="Name">Entry name.</param>
/// <param name="Command">What runs (command line or path).</param>
/// <param name="Location">Where it is registered, readable ("HKCU\...\Run", "~/.config/autostart", "~/Library/LaunchAgents").</param>
/// <param name="Scope">User or machine.</param>
/// <param name="Enabled">False when present but disabled (Windows StartupApproved, Hidden=true, Disabled key).</param>
public sealed record StartupItem(string Name, string Command, string Location, StartupScope Scope, bool Enabled);

/// <summary>Lists programs that start at login.</summary>
public interface IStartupItems
{
    IReadOnlyList<StartupItem> GetStartupItems();
}

/// <param name="UserName">Account name.</param>
/// <param name="Domain">Domain or host, or null.</param>
/// <param name="SessionId">OS session id (Windows session, Unix line/tty index), or null.</param>
/// <param name="State">"Active", "Disconnected", "Idle", … as the OS reports it.</param>
/// <param name="Terminal">Console, RDP client, tty or display, or null.</param>
/// <param name="LogonTime">Logon time, or null when unknown.</param>
public sealed record UserSession(string UserName, string? Domain, int? SessionId, string State, string? Terminal,
    DateTimeOffset? LogonTime);

/// <summary>Lists logged-on users.</summary>
public interface IUserSessions
{
    IReadOnlyList<UserSession> GetSessions();
}
