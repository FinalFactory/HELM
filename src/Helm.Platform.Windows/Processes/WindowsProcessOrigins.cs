using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Platform.Windows.SystemInfo;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Processes;

/// <summary>
/// Where a process comes from, for its details: the user logged on to its session (who started it, also for
/// processes running as another account) and the services it hosts (the "Services" of a svchost).
/// </summary>
/// <remarks>
/// <para>
/// Details are fetched once per new process, so both are cached. Session users are cached per session: a session id
/// gets another user only after a logoff, so an entry is asked again after <see cref="SessionUserMaxAge"/>. Services
/// come from one <c>EnumServicesStatusExW(SERVICE_ACTIVE)</c> call (~0.6 ms) as a pid → names map, built again when
/// older than <see cref="ServicesMaxAge"/> or when the process started after the map was built (a new host would
/// otherwise miss its services). A service reports its pid once its host has loaded it, so a host asked about in its
/// first milliseconds may still show none; the tracker asks a process at its first read, usually later than that.
/// </para>
/// <para>Neither needs elevation. Not thread-safe: the process source calls it under its lock.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsProcessOrigins(TimeProvider time)
{
    private static readonly TimeSpan SessionUserMaxAge = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ServicesMaxAge = TimeSpan.FromSeconds(5);

    private readonly Dictionary<uint, SessionUser> _sessionUsers = [];
    private Dictionary<int, string> _services = [];
    private byte[] _buffer = new byte[64 * 1024];
    private long _servicesTimestamp;
    private long _servicesUtcTicks = long.MinValue;

    /// <summary>Times the services map was built (for tests).</summary>
    internal int ServiceListings { get; private set; }

    /// <summary>
    /// The user logged on to session <paramref name="sessionId"/>; null for session 0 (services, no user) and for a
    /// session nobody is logged on to.
    /// </summary>
    public string? SessionUserOf(uint sessionId)
    {
        if (sessionId == 0)
        {
            return null;
        }

        var now = time.GetTimestamp();
        if (_sessionUsers.TryGetValue(sessionId, out var cached) &&
            time.GetElapsedTime(cached.Timestamp, now) < SessionUserMaxAge)
        {
            return cached.Name;
        }

        var name = WindowsUserSessions.UserNameOf(sessionId);
        _sessionUsers[sessionId] = new SessionUser(name, now);
        return name;
    }

    /// <summary>
    /// The short names of the running services hosted by the process, comma-separated in the service manager's order
    /// (<c>Dnscache, nsi</c>); null when it hosts none or the service manager cannot be asked.
    /// </summary>
    public string? ServicesOf(int processId, long startTimeTicks)
    {
        var now = time.GetTimestamp();
        if (ServiceListings == 0 || time.GetElapsedTime(_servicesTimestamp, now) >= ServicesMaxAge ||
            startTimeTicks > _servicesUtcTicks)
        {
            // Taken before the listing: a process that starts during it is asked again next time.
            _servicesUtcTicks = time.GetUtcNow().UtcTicks;
            _services = ReadServices();
            _servicesTimestamp = now;
            ServiceListings++;
        }

        return _services.GetValueOrDefault(processId);
    }

    private Dictionary<int, string> ReadServices()
    {
        var manager = OpenSCManager(null, null, ScManagerConnect | ScManagerEnumerateService);
        if (manager == 0)
        {
            return [];
        }

        try
        {
            var byProcess = new Dictionary<int, string>();
            WindowsServiceList.Enumerate(manager, ServiceActive, ref _buffer, entry =>
            {
                var processId = (int)entry.Status.ProcessId;
                if (processId == 0 || Marshal.PtrToStringUni(entry.ServiceName) is not { Length: > 0 } name)
                {
                    return;
                }

                byProcess[processId] = byProcess.TryGetValue(processId, out var others) ? $"{others}, {name}" : name;
            });
            return byProcess;
        }
        catch (Win32Exception)
        {
            return [];
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private readonly record struct SessionUser(string? Name, long Timestamp);
}
