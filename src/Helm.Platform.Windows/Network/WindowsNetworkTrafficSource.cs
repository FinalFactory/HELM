using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Network;

/// <summary>
/// Per-process network traffic from a real-time ETW session on <c>Microsoft-Windows-Kernel-Network</c>: every TCP/UDP
/// send and receive event carries the owning process and the payload size (see <see cref="KernelNetworkEvents"/>).
/// Needs administrator rights (starting a trace session does); registered only when HELM runs elevated.
/// </summary>
/// <remarks>
/// <para>
/// Each source has its own session, named <c>HELM-Network-{pid}-{process start time}-{n}</c>
/// (<see cref="SessionPrefix"/>), so two HELM instances (the service and an elevated window, two elevated windows, the
/// elevated tests) never stop each other's session. ETW sessions outlive their controller: at start, sessions with
/// that prefix whose process is gone (no process with that pid, or one started at another time) are stopped. A
/// session whose owner cannot be checked is left alone. <see cref="Dispose"/> stops the session by its own name (never
/// by a logger handle that may have been reused), closes the consumer and waits for the event thread.
/// </para>
/// <para>
/// Events are delivered on a dedicated background thread that blocks in <c>ProcessTrace</c>; the callback is an
/// <see cref="UnmanagedCallersOnlyAttribute"/> function that adds the bytes to a <see cref="ProcessTrafficTable"/>
/// under a short lock. <see cref="Read"/> copies the cumulative totals (allocation-free once the caller's dictionary
/// has grown). Buffers are flushed at least once per second, so the counts lag by up to a second.
/// </para>
/// <para>
/// Cost grows with traffic: one event per send/receive call (not per packet). Not measured: this machine's tests run
/// without elevation, so the session could never be started here.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsNetworkTrafficSource : IProcessMetricSource, IDisposable
{
    /// <summary>Start of every HELM traffic session name; the rest identifies the owning process and source.</summary>
    public const string SessionPrefix = "HELM-Network-";

    /// <summary>What the diagnostics say when HELM is not elevated.</summary>
    public const string NeedsElevation =
        "Per-app network traffic needs HELM running as administrator (or the HELM service).";

    private const int ErrorNoSystemResources = 1450;

    /// <summary>Room for a session's logger name and log file name in a query buffer (characters each).</summary>
    private const int QueryNameChars = 1024;

    private static int s_sequence;

    private readonly Lock _lock = new();
    private readonly ProcessTrafficTable _table = new();
    private readonly string _sessionName;
    private GCHandle _self;
    private EventTraceProperties* _properties;
    private int _propertiesBytes;
    private char* _loggerName;
    private EventTraceLogfile* _logfile;
    private ulong _session;
    private ulong _trace = InvalidProcessTraceHandle;
    private Thread? _thread;
    private long _events;
    private long _counted;
    private bool _disposed;

    private WindowsNetworkTrafficSource()
    {
        _self = GCHandle.Alloc(this);
        _sessionName = InstanceSessionName(Environment.ProcessId, CurrentProcessStartTime(),
            Interlocked.Increment(ref s_sequence));
    }

    public ProcessFields Fields => ProcessFields.Network;

    /// <summary>The name of this source's ETW session.</summary>
    public string SessionName => _sessionName;

    /// <summary>Events delivered by the session so far.</summary>
    public long Events => Interlocked.Read(ref _events);

    /// <summary>Events that were sends or receives and were counted.</summary>
    public long CountedEvents => Interlocked.Read(ref _counted);

    /// <summary>The event callback; tests call it with synthetic records.</summary>
    internal static delegate* unmanaged<EventRecord*, void> Callback => &OnEvent;

    /// <summary>The value an event record's UserContext carries for this source.</summary>
    internal nint Context => GCHandle.ToIntPtr(_self);

    /// <summary>Starts the session and its consumer thread; null with the reason when that fails.</summary>
    public static WindowsNetworkTrafficSource? TryStart(out string? failure)
    {
        var source = new WindowsNetworkTrafficSource();
        if (source.Start(out failure))
        {
            return source;
        }

        source.Dispose();
        return null;
    }

    /// <summary>A source without a session, for feeding events through <see cref="Callback"/> in tests.</summary>
    internal static WindowsNetworkTrafficSource CreateDetached() => new();

    public bool Read(Dictionary<int, ProcessMetrics> metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        lock (_lock)
        {
            // A consumer thread that has ended (session stopped by someone else) delivers nothing any more.
            if (_disposed || (_thread is not null && !_thread.IsAlive))
            {
                metrics.Clear();
                return false;
            }
        }

        _table.CopyTo(metrics);
        return true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_session != 0)
            {
                // By name: the name is this source's alone, while the logger id behind _session may already belong
                // to another session if this one was stopped from outside.
                ResetProperties();
                _ = ControlTrace(0, _loggerName, _properties, EventTraceControlStop);
                _session = 0;
            }

            if (_trace != InvalidProcessTraceHandle)
            {
                _ = CloseTrace(_trace);
                _trace = InvalidProcessTraceHandle;
            }

            // The consumer thread reads the logfile structure and calls back through the handle until it returns.
            if (_thread is not null && !_thread.Join(TimeSpan.FromSeconds(5)))
            {
                return; // leak the native memory and the handle rather than free them under a running thread
            }

            FreeNative();
            if (_self.IsAllocated)
            {
                _self.Free();
            }
        }
    }

    /// <summary>Counts one event; called on the ETW thread.</summary>
    internal void OnEvent(ushort eventId, ReadOnlySpan<byte> payload)
    {
        Interlocked.Increment(ref _events);
        if (KernelNetworkEvents.TryParse(eventId, payload, out var processId, out var bytes, out var direction, out _))
        {
            Interlocked.Increment(ref _counted);
            _table.Add(processId, direction, bytes);
        }
    }

    internal static string Describe(uint error) => error switch
    {
        5 => "access denied (needs administrator rights)",
        ErrorNoSystemResources => "too many ETW sessions are running (Windows allows 64)",
        _ => string.Create(CultureInfo.InvariantCulture, $"Windows error {error} ({Marshal.GetPInvokeErrorMessage((int)error)})"),
    };

    private bool Start(out string? failure)
    {
        _propertiesBytes = sizeof(EventTraceProperties) + ((_sessionName.Length + 1) * sizeof(char));
        _properties = (EventTraceProperties*)NativeMemory.AllocZeroed((nuint)_propertiesBytes);
        _loggerName = (char*)NativeMemory.AllocZeroed((nuint)((_sessionName.Length + 1) * sizeof(char)));
        _sessionName.AsSpan().CopyTo(new Span<char>(_loggerName, _sessionName.Length));

        StopLeftoverSessions(IsProcessRunning);
        ulong session;
        ResetProperties();
        var result = StartTrace(&session, _loggerName, _properties);
        if (result == ErrorAlreadyExists)
        {
            // Only a dead process with this pid and start time could have used this name: stop its session and start
            // a fresh one.
            ResetProperties();
            _ = ControlTrace(0, _loggerName, _properties, EventTraceControlStop);
            ResetProperties();
            result = StartTrace(&session, _loggerName, _properties);
        }

        if (result != ErrorSuccess)
        {
            failure = "Per-app network traffic is not available: the ETW session could not be started: " + Describe(result) + ".";
            return false;
        }

        _session = session;
        var provider = KernelNetworkEvents.ProviderId;
        result = EnableTraceEx2(_session, &provider, EventControlCodeEnableProvider, TraceLevelInformation,
            KernelNetworkEvents.Keywords, 0, 0, null);
        if (result != ErrorSuccess)
        {
            failure = "Per-app network traffic is not available: the Kernel-Network provider could not be enabled: " +
                Describe(result) + ".";
            return false;
        }

        _logfile = (EventTraceLogfile*)NativeMemory.AllocZeroed((nuint)sizeof(EventTraceLogfile));
        _logfile->LoggerName = _loggerName;
        _logfile->ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord;
        _logfile->EventRecordCallback = &OnEvent;
        _logfile->Context = Context;
        _trace = OpenTrace(_logfile);
        if (_trace == InvalidProcessTraceHandle)
        {
            failure = "Per-app network traffic is not available: the ETW session could not be opened: " +
                Describe((uint)Marshal.GetLastPInvokeError()) + ".";
            return false;
        }

        var trace = _trace;
        _thread = new Thread(() => Consume(trace))
        {
            IsBackground = true,
            Name = "HELM network trace",
        };
        _thread.Start();
        failure = null;
        return true;
    }

    /// <summary><c>HELM-Network-{pid}-{process creation FILETIME, hex}-{sequence}</c>.</summary>
    internal static string InstanceSessionName(int processId, long processStartTime, int sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"{SessionPrefix}{processId}-{processStartTime:x}-{sequence}");

    /// <summary>The owning process of a session named by <see cref="InstanceSessionName"/>.</summary>
    internal static bool TryParseOwner(ReadOnlySpan<char> name, out int processId, out long processStartTime)
    {
        processId = 0;
        processStartTime = 0;
        if (!name.StartsWith(SessionPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = name[SessionPrefix.Length..];
        var dash = rest.IndexOf('-');
        if (dash <= 0 || !int.TryParse(rest[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out processId) ||
            processId <= 0)
        {
            return false;
        }

        rest = rest[(dash + 1)..];
        dash = rest.IndexOf('-');
        return dash > 0 &&
            long.TryParse(rest[..dash], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                out processStartTime) &&
            int.TryParse(rest[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a HELM traffic session whose process is gone. <paramref name="isRunning"/>
    /// says whether the process with that pid and creation time still runs (null: cannot tell, so it is kept; so is a
    /// session whose creator could not read its own start time, 0).
    /// </summary>
    internal static bool IsLeftover(ReadOnlySpan<char> name, Func<int, long, bool?> isRunning) =>
        TryParseOwner(name, out var processId, out var startTime) && startTime != 0 &&
        isRunning(processId, startTime) == false;

    /// <summary>Whether the process with this pid and creation time (FILETIME) runs; null when it cannot be checked.</summary>
    internal static bool? IsProcessRunning(int processId, long startTime)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)processId);
        if (handle == 0)
        {
            return Marshal.GetLastPInvokeError() == ErrorInvalidParameter ? false : null;
        }

        try
        {
            if (!GetProcessTimes(handle, out var creation, out _, out _, out _) ||
                !GetExitCodeProcess(handle, out var exitCode))
            {
                return null;
            }

            // Another process under a reused pid, or this one has exited (someone still holds a handle to it).
            return creation == startTime && exitCode == StillActive;
        }
        finally
        {
            _ = CloseProcessHandle(handle);
        }
    }

    /// <summary>The names of the running ETW sessions this process may see (empty when it may not list them).</summary>
    internal static List<string> ListSessions()
    {
        const int bufferBytes = 2 * QueryNameChars * sizeof(char);
        var bytes = sizeof(EventTraceProperties) + bufferBytes;
        var block = (byte*)NativeMemory.AllocZeroed((nuint)(bytes * MaximumLoggers));
        var array = stackalloc EventTraceProperties*[MaximumLoggers];
        var names = new List<string>();
        try
        {
            for (var i = 0; i < MaximumLoggers; i++)
            {
                var properties = (EventTraceProperties*)(block + (i * bytes));
                properties->WnodeBufferSize = (uint)bytes;
                properties->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
                properties->LogFileNameOffset = (uint)(sizeof(EventTraceProperties) + (QueryNameChars * sizeof(char)));
                array[i] = properties;
            }

            uint count = 0;
            var result = QueryAllTraces(array, MaximumLoggers, &count);
            if (result is not ErrorSuccess and not ErrorMoreData)
            {
                return names;
            }

            for (var i = 0; i < Math.Min((int)count, MaximumLoggers); i++)
            {
                var name = new ReadOnlySpan<char>((byte*)array[i] + array[i]->LoggerNameOffset, QueryNameChars);
                var end = name.IndexOf('\0');
                names.Add(new string(end < 0 ? name : name[..end]));
            }

            return names;
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    /// <summary>Stops the HELM traffic sessions whose process is gone; returns their names.</summary>
    internal static List<string> StopLeftoverSessions(Func<int, long, bool?> isRunning)
    {
        var stopped = new List<string>();
        foreach (var name in ListSessions())
        {
            if (IsLeftover(name, isRunning) && StopSession(name))
            {
                stopped.Add(name);
            }
        }

        return stopped;
    }

    /// <summary>Stops the session with this name; true when it was running.</summary>
    internal static bool StopSession(string name)
    {
        var bytes = sizeof(EventTraceProperties) + (2 * QueryNameChars * sizeof(char));
        var properties = (EventTraceProperties*)NativeMemory.AllocZeroed((nuint)bytes);
        try
        {
            properties->WnodeBufferSize = (uint)bytes;
            properties->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
            properties->LogFileNameOffset = (uint)(sizeof(EventTraceProperties) + (QueryNameChars * sizeof(char)));
            fixed (char* text = name)
            {
                return ControlTrace(0, text, properties, EventTraceControlStop) == ErrorSuccess;
            }
        }
        finally
        {
            NativeMemory.Free(properties);
        }
    }

    private static long CurrentProcessStartTime()
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, 0, (uint)Environment.ProcessId);
        if (handle == 0)
        {
            return 0;
        }

        try
        {
            return GetProcessTimes(handle, out var creation, out _, out _, out _) ? creation : 0;
        }
        finally
        {
            _ = CloseProcessHandle(handle);
        }
    }

    /// <summary>Delivers events until the session stops or the trace is closed.</summary>
    private static void Consume(ulong trace) => _ = ProcessTrace(&trace, 1, null, null);

    /// <summary>Sets the fields StartTrace/ControlTrace read; they also write into the structure.</summary>
    private void ResetProperties()
    {
        new Span<byte>(_properties, _propertiesBytes).Clear();
        _properties->WnodeBufferSize = (uint)_propertiesBytes;
        _properties->WnodeFlags = WnodeFlagTracedGuid;
        _properties->WnodeClientContext = 1; // QueryPerformanceCounter timestamps
        _properties->LogFileMode = EventTraceRealTimeMode;
        _properties->FlushTimer = 1;
        _properties->BufferSize = 64;
        _properties->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
    }

    private void FreeNative()
    {
        NativeMemory.Free(_properties);
        NativeMemory.Free(_loggerName);
        NativeMemory.Free(_logfile);
        _properties = null;
        _loggerName = null;
        _logfile = null;
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(EventRecord* record)
    {
#pragma warning disable CA1031 // An exception must never unwind into the ETW consumer: it would end the process.
        try
        {
            if (record->UserContext == 0 || record->ProviderId != KernelNetworkEvents.ProviderId ||
                GCHandle.FromIntPtr(record->UserContext).Target is not WindowsNetworkTrafficSource source)
            {
                return;
            }

            var payload = record->UserData == null
                ? ReadOnlySpan<byte>.Empty
                : new ReadOnlySpan<byte>(record->UserData, record->UserDataLength);
            source.OnEvent(record->EventId, payload);
        }
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }
}
