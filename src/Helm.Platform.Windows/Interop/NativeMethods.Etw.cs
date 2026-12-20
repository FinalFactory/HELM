using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Event Tracing for Windows: a real-time session HELM controls and consumes. Layouts are x64 and were checked with
// MSVC against evntrace.h / evntcons.h of SDK 10.0.26100 (tests/…/Network/KernelNetworkTests.cs pins the offsets).
internal static partial class NativeMethods
{
    public const uint WnodeFlagTracedGuid = 0x0002_0000;
    public const uint EventTraceRealTimeMode = 0x0000_0100;
    public const uint ProcessTraceModeRealTime = 0x0000_0100;
    public const uint ProcessTraceModeEventRecord = 0x1000_0000;
    public const uint EventControlCodeEnableProvider = 1;
    public const uint EventTraceControlQuery = 0;
    public const uint EventTraceControlStop = 1;
    public const byte TraceLevelInformation = 4;
    public const ulong InvalidProcessTraceHandle = ulong.MaxValue;
    public const uint ErrorAlreadyExists = 183;
    public const uint ErrorWmiInstanceNotFound = 4201;
    public const uint ErrorCancelled = 1223;

    /// <summary>Most sessions Windows runs at once (MAXIMUM_LOGGERS).</summary>
    public const int MaximumLoggers = 64;

    /// <summary>EVENT_TRACE_PROPERTIES (120 bytes); the session name follows at <see cref="LoggerNameOffset"/>.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    public struct EventTraceProperties
    {
        /// <summary>WNODE_HEADER.BufferSize: the whole allocation, names included.</summary>
        [FieldOffset(0)] public uint WnodeBufferSize;
        [FieldOffset(24)] public Guid WnodeGuid;

        /// <summary>Clock: 1 = QueryPerformanceCounter.</summary>
        [FieldOffset(40)] public uint WnodeClientContext;

        [FieldOffset(44)] public uint WnodeFlags;

        /// <summary>Buffer size in KB.</summary>
        [FieldOffset(48)] public uint BufferSize;

        [FieldOffset(52)] public uint MinimumBuffers;
        [FieldOffset(56)] public uint MaximumBuffers;
        [FieldOffset(64)] public uint LogFileMode;

        /// <summary>Seconds after which a partly filled buffer is delivered.</summary>
        [FieldOffset(68)] public uint FlushTimer;

        [FieldOffset(88)] public uint EventsLost;
        [FieldOffset(100)] public uint RealTimeBuffersLost;
        [FieldOffset(112)] public uint LogFileNameOffset;
        [FieldOffset(116)] public uint LoggerNameOffset;
    }

    /// <summary>EVENT_TRACE_LOGFILEW (448 bytes); only the fields a real-time EVENT_RECORD consumer sets.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    public unsafe struct EventTraceLogfile
    {
        [FieldOffset(8)] public char* LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(416)] public uint EventsLost;
        [FieldOffset(424)] public delegate* unmanaged<EventRecord*, void> EventRecordCallback;
        [FieldOffset(432)] public uint IsKernelTrace;
        [FieldOffset(440)] public nint Context;
    }

    /// <summary>EVENT_RECORD (112 bytes) with the EVENT_HEADER fields the parser needs.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    public unsafe struct EventRecord
    {
        [FieldOffset(0)] public ushort Size;
        [FieldOffset(4)] public ushort Flags;
        [FieldOffset(12)] public uint ProcessId;
        [FieldOffset(16)] public long TimeStamp;
        [FieldOffset(24)] public Guid ProviderId;

        /// <summary>EVENT_DESCRIPTOR.Id.</summary>
        [FieldOffset(40)] public ushort EventId;

        [FieldOffset(42)] public byte Version;
        [FieldOffset(45)] public byte Opcode;
        [FieldOffset(86)] public ushort UserDataLength;
        [FieldOffset(96)] public byte* UserData;
        [FieldOffset(104)] public nint UserContext;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "StartTraceW")]
    public static unsafe partial uint StartTrace(ulong* sessionHandle, char* sessionName, EventTraceProperties* properties);

    [LibraryImport("advapi32.dll", EntryPoint = "ControlTraceW")]
    public static unsafe partial uint ControlTrace(ulong sessionHandle, char* sessionName,
        EventTraceProperties* properties, uint controlCode);

    [LibraryImport("advapi32.dll")]
    public static unsafe partial uint EnableTraceEx2(ulong sessionHandle, Guid* providerId, uint controlCode,
        byte level, ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, void* parameters);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
    public static unsafe partial ulong OpenTrace(EventTraceLogfile* logfile);

    /// <summary>Blocks, delivering events to the callback, until the session stops or the trace is closed.</summary>
    [LibraryImport("advapi32.dll")]
    public static unsafe partial uint ProcessTrace(ulong* handles, uint count, long* startTime, long* endTime);

    [LibraryImport("advapi32.dll")]
    public static partial uint CloseTrace(ulong traceHandle);

    public const uint StillActive = 259;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetExitCodeProcess(nint process, out uint exitCode);

    /// <summary>
    /// Fills one EVENT_TRACE_PROPERTIES per running session (each with room for its names); ERROR_MORE_DATA when
    /// there are more sessions than buffers.
    /// </summary>
    [LibraryImport("advapi32.dll", EntryPoint = "QueryAllTracesW")]
    public static unsafe partial uint QueryAllTraces(EventTraceProperties** propertyArray, uint propertyArrayCount,
        uint* loggerCount);
}
