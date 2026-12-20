using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.SystemInfo;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.SystemInfo;

/// <summary>
/// Windows services (SERVICE_WIN32: own- and shared-process services, including per-user service instances) from
/// the service control manager. Each service's configuration is read with only SERVICE_QUERY_CONFIG; a service whose
/// configuration is denied keeps its name, state and pid, and its other fields stay null.
/// </summary>
/// <remarks>
/// <para>
/// Listing names and states is one call (~0.6 ms for ~330 services), but the configuration takes three round trips
/// to the service control manager per service (~130 ms in total; descriptions are the slowest because the manager
/// resolves their MUI strings). The configuration is therefore cached per service and read again only when the
/// service's registry key (HKLM\SYSTEM\CurrentControlSet\Services\name) has a different last-write time: start type,
/// delayed start, account, binary path and description are all values of that key, and start triggers are its
/// TriggerInfo subkey. Triggers are queried only for demand-start services ("Manual (Trigger Start)"; one more round
/// trip each, cached the same way). A service whose key cannot be read, or whose configuration was denied, is never
/// cached.
/// </para>
/// <para>Thread-safe: one call at a time uses the reusable buffers and the cache.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsServiceList : IServiceList
{
    // QUERY_SERVICE_CONFIGW and SERVICE_DESCRIPTIONW are at most 8 KiB each (documented limit).
    private const int ConfigBufferBytes = 8 * 1024;

    // EnumServicesStatusExW accepts at most 256 KiB.
    private const int MaxEnumBufferBytes = 256 * 1024;

    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services\";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Configuration> _configs = new(StringComparer.OrdinalIgnoreCase);
    private byte[] _enumBuffer = new byte[96 * 1024];
    private byte[] _configBuffer = new byte[ConfigBufferBytes];
    private int _generation;

    /// <summary>Services whose configuration was read from the service control manager in the last listing.</summary>
    internal int LastConfigQueries { get; private set; }

    /// <exception cref="Win32Exception">The service control manager cannot be opened at all.</exception>
    public IReadOnlyList<ServiceInfo> GetServices()
    {
        lock (_gate)
        {
            var manager = OpenSCManager(null, null, ScManagerConnect | ScManagerEnumerateService);
            if (manager == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            try
            {
                _generation++;
                LastConfigQueries = 0;
                var services = Enumerate(manager);
                PruneCache();
                return services;
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }
    }

    private List<ServiceInfo> Enumerate(nint manager)
    {
        var services = new List<ServiceInfo>(capacity: 400);
        Enumerate(manager, ServiceStateAll, ref _enumBuffer, entry => services.Add(Describe(manager, in entry)));
        return services;
    }

    /// <summary>
    /// Calls <paramref name="visit"/> for every SERVICE_WIN32 service in <paramref name="serviceState"/>
    /// (SERVICE_ACTIVE, SERVICE_INACTIVE or both). The entry's strings point into <paramref name="buffer"/> and are
    /// valid only during the call. The buffer grows so the next listing needs one call.
    /// </summary>
    /// <exception cref="Win32Exception">The listing failed.</exception>
    internal static void Enumerate(nint manager, uint serviceState, ref byte[] buffer,
        Action<EnumServiceStatusProcess> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        uint resume = 0;
        while (true)
        {
            uint needed = 0;
            uint returned = 0;
            bool done;
            int error;
            fixed (byte* bytes = buffer)
            {
                done = EnumServicesStatusEx(manager, ScEnumProcessInfo, ServiceWin32, serviceState, bytes,
                    (uint)buffer.Length, &needed, &returned, &resume, null);
                error = done ? 0 : Marshal.GetLastPInvokeError();
                if (done || error == ErrorMoreData)
                {
                    var entries = (EnumServiceStatusProcess*)bytes;
                    for (var i = 0; i < returned; i++)
                    {
                        visit(entries[i]);
                    }
                }
            }

            if (done)
            {
                return;
            }

            if (error != ErrorMoreData)
            {
                throw new Win32Exception(error);
            }

            // Continue from the resume handle; grow so the next listing needs one call.
            if (needed > 0 && buffer.Length < MaxEnumBufferBytes)
            {
                buffer = new byte[Math.Min(buffer.Length + (int)needed, MaxEnumBufferBytes)];
            }
        }
    }

    private ServiceInfo Describe(nint manager, in EnumServiceStatusProcess entry)
    {
        var name = new string((char*)entry.ServiceName);
        var displayName = ResolveIndirect(StringOrNull(entry.DisplayName)) ?? name;
        var state = ToState(entry.Status.CurrentState, entry.Status.Win32ExitCode);
        int? processId = entry.Status.ProcessId != 0 ? (int)entry.Status.ProcessId : null;

        var config = GetConfiguration(manager, name);
        return new ServiceInfo(name, displayName, config.Description, state, config.StartMode, processId,
            config.Account, config.ExecutablePath);
    }

    private Configuration GetConfiguration(nint manager, string name)
    {
        var writeTime = KeyWriteTime(name);
        if (writeTime != 0 && _configs.TryGetValue(name, out var cached) && cached.KeyWriteTime == writeTime)
        {
            cached.Generation = _generation;
            return cached;
        }

        LastConfigQueries++;
        var config = QueryConfiguration(manager, name, out var complete);
        if (writeTime != 0 && complete)
        {
            config.KeyWriteTime = writeTime;
            config.Generation = _generation;
            _configs[name] = config;
        }
        else
        {
            _configs.Remove(name);
        }

        return config;
    }

    /// <summary>Reads the configuration from the service control manager; denied fields stay null.</summary>
    /// <param name="complete">False when the configuration could not be read, so it must not be cached.</param>
    private Configuration QueryConfiguration(nint manager, string name, out bool complete)
    {
        var result = new Configuration();
        var service = OpenService(manager, name, ServiceQueryConfig);
        if (service == 0)
        {
            complete = false;
            return result;
        }

        try
        {
            complete = Query(service, -1);
            if (complete)
            {
                fixed (byte* buffer = _configBuffer)
                {
                    var config = (QueryServiceConfig*)buffer;
                    result.Account = StringOrNull(config->ServiceStartName);
                    result.ExecutablePath = StringOrNull(config->BinaryPathName);
                    var startType = config->StartType;
                    // Triggers only change what a demand-start service does; delayed matters only for auto start.
                    result.StartMode = ToStartMode(startType, startType == ServiceAutoStart && IsDelayed(service),
                        startType == ServiceDemandStart && HasTriggers(service));
                }
            }

            if (Query(service, (int)ServiceConfigDescription))
            {
                fixed (byte* buffer = _configBuffer)
                {
                    // SERVICE_DESCRIPTIONW: a single string pointer.
                    result.Description = ResolveIndirect(StringOrNull(*(nint*)buffer));
                }
            }

            return result;
        }
        finally
        {
            CloseServiceHandle(service);
        }
    }

    private bool IsDelayed(nint service)
    {
        if (!Query(service, (int)ServiceConfigDelayedAutoStartInfo))
        {
            return false;
        }

        fixed (byte* buffer = _configBuffer)
        {
            // SERVICE_DELAYED_AUTO_START_INFO: one BOOL.
            return *(int*)buffer != 0;
        }
    }

    /// <summary>
    /// True when the service has start triggers. They live in the service key's <c>TriggerInfo</c> subkey, whose
    /// creation or removal changes the service key's write time, so the configuration cache stays correct.
    /// </summary>
    private bool HasTriggers(nint service)
    {
        if (!Query(service, (int)ServiceConfigTriggerInfo))
        {
            return false;
        }

        fixed (byte* buffer = _configBuffer)
        {
            // SERVICE_TRIGGER_INFO: DWORD cTriggers first.
            return *(uint*)buffer != 0;
        }
    }

    /// <summary>
    /// Fills <see cref="_configBuffer"/> with QueryServiceConfigW (<paramref name="level"/> -1) or QueryServiceConfig2W.
    /// </summary>
    private bool Query(nint service, int level)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint needed = 0;
            bool ok;
            fixed (byte* buffer = _configBuffer)
            {
                ok = level < 0
                    ? QueryServiceConfigNative(service, buffer, (uint)_configBuffer.Length, &needed)
                    : QueryServiceConfig2(service, (uint)level, buffer, (uint)_configBuffer.Length, &needed);
            }

            if (ok)
            {
                return true;
            }

            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || needed <= _configBuffer.Length)
            {
                return false;
            }

            _configBuffer = new byte[needed];
        }

        return false;
    }

    /// <summary>The last-write time (FILETIME) of the service's registry key, or 0 when it cannot be read.</summary>
    private static long KeyWriteTime(string name)
    {
        if (RegOpenKeyEx(HkeyLocalMachine, ServicesKey + name, 0, KeyQueryValue, out var key) != 0)
        {
            return 0;
        }

        try
        {
            long writeTime = 0;
            return RegQueryInfoKey(key, null, null, null, null, null, null, null, null, null, null, &writeTime) == 0
                ? writeTime
                : 0;
        }
        finally
        {
            _ = RegCloseKey(key);
        }
    }

    /// <summary>Drops services that were not listed this time (uninstalled, or per-user instances that ended).</summary>
    private void PruneCache()
    {
        List<string>? gone = null;
        foreach (var (name, config) in _configs)
        {
            if (config.Generation != _generation)
            {
                (gone ??= []).Add(name);
            }
        }

        foreach (var name in gone ?? [])
        {
            _configs.Remove(name);
        }
    }

    internal static ServiceState ToState(uint currentState, uint win32ExitCode) => currentState switch
    {
        // A stopped service that reported an error when it stopped. 1077 only says "never started since boot".
        ServiceStopped when win32ExitCode is not 0 and not ErrorServiceNeverStarted => ServiceState.Failed,
        ServiceStopped => ServiceState.Stopped,
        ServiceStartPending or ServiceContinuePending => ServiceState.Starting,

        ServiceStopPending => ServiceState.Stopping,
        ServicePausePending => ServiceState.Pausing,
        ServiceRunning => ServiceState.Running,
        ServicePaused => ServiceState.Paused,
        _ => ServiceState.Unknown,
    };

    /// <param name="startType">SERVICE_*_START.</param>
    /// <param name="delayed">Automatic (Delayed Start).</param>
    /// <param name="triggered">
    /// The service has start triggers. Only a demand-start service becomes "Manual (Trigger Start)"; an automatic one
    /// starts with the machine anyway, a disabled one never.
    /// </param>
    internal static ServiceStartMode ToStartMode(uint startType, bool delayed, bool triggered) => startType switch
    {
        // Boot and system start exist for drivers only; both start with the machine.
        ServiceBootStart or ServiceSystemStart => ServiceStartMode.Automatic,
        ServiceAutoStart => delayed ? ServiceStartMode.AutomaticDelayed : ServiceStartMode.Automatic,
        ServiceDemandStart => triggered ? ServiceStartMode.TriggerStart : ServiceStartMode.Manual,
        ServiceDisabled => ServiceStartMode.Disabled,
        _ => ServiceStartMode.Unknown,
    };

    /// <summary>
    /// Resolves an indirect string ("@%SystemRoot%\system32\x.dll,-100") in the user's UI language; null when it
    /// cannot be resolved (an unresolved reference is not a description). Other strings are returned unchanged.
    /// </summary>
    internal static string? ResolveIndirect(string? text)
    {
        if (text is null || !text.StartsWith('@'))
        {
            return text;
        }

        const int capacity = 2048;
        var output = stackalloc char[capacity];
        fixed (char* source = text)
        {
            if (SHLoadIndirectString(source, output, capacity, 0) != 0)
            {
                return null;
            }
        }

        var resolved = new string(output);
        return resolved.Length == 0 ? null : resolved;
    }

    private static string? StringOrNull(nint text)
    {
        if (text == 0)
        {
            return null;
        }

        var value = new string((char*)text);
        return value.Length == 0 ? null : value;
    }

    /// <summary>The configuration part of a <see cref="ServiceInfo"/>, cached between listings.</summary>
    private sealed class Configuration
    {
        public ServiceStartMode StartMode { get; set; }

        public string? Account { get; set; }

        public string? ExecutablePath { get; set; }

        public string? Description { get; set; }

        public long KeyWriteTime { get; set; }

        public int Generation { get; set; }
    }
}
