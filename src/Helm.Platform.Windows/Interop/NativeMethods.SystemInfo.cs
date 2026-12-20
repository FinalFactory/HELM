using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Interop for the System lists (services, user sessions) and hang detection. Struct layouts follow 64-bit Windows
// (winsvc.h, wtsapi32.h); tests/Helm.Platform.Windows.Tests/SystemInfo/SystemInfoStructLayoutTests.cs pins them.
internal static partial class NativeMethods
{
    // ---- advapi32: service control manager ------------------------------------------------------------------------

    public const uint ScManagerConnect = 0x0001;
    public const uint ScManagerEnumerateService = 0x0004;

    public const uint ServiceQueryConfig = 0x0001;
    public const uint ServiceQueryStatus = 0x0004;
    public const uint ServiceStart = 0x0010;
    public const uint ServiceStop = 0x0020;

    /// <summary>SERVICE_WIN32: own-process and shared-process services (per-user service instances included).</summary>
    public const uint ServiceWin32 = 0x30;

    public const uint ServiceActive = 0x01;
    public const uint ServiceStateAll = 0x03;
    public const int ScEnumProcessInfo = 0;

    public const uint ServiceControlStop = 0x01;

    public const uint ServiceConfigDescription = 1;
    public const uint ServiceConfigDelayedAutoStartInfo = 3;

    /// <summary>SERVICE_CONFIG_TRIGGER_INFO: SERVICE_TRIGGER_INFO, whose first DWORD is the trigger count.</summary>
    public const uint ServiceConfigTriggerInfo = 8;

    public const uint ServiceBootStart = 0;
    public const uint ServiceSystemStart = 1;
    public const uint ServiceAutoStart = 2;
    public const uint ServiceDemandStart = 3;
    public const uint ServiceDisabled = 4;

    public const uint ServiceStopped = 1;
    public const uint ServiceStartPending = 2;
    public const uint ServiceStopPending = 3;
    public const uint ServiceRunning = 4;
    public const uint ServiceContinuePending = 5;
    public const uint ServicePausePending = 6;
    public const uint ServicePaused = 7;

    public const int ErrorMoreData = 234;
    public const int ErrorServiceSpecificError = 1066;
    public const int ErrorServiceNeverStarted = 1077;

    /// <summary>SERVICE_STATUS_PROCESS (36 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    /// <summary>ENUM_SERVICE_STATUS_PROCESSW (56 bytes on x64); the strings point into the same buffer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EnumServiceStatusProcess
    {
        public nint ServiceName;
        public nint DisplayName;
        public ServiceStatusProcess Status;
    }

    /// <summary>QUERY_SERVICE_CONFIGW (64 bytes on x64); the strings point into the same buffer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct QueryServiceConfig
    {
        public uint ServiceType;
        public uint StartType;
        public uint ErrorControl;
        public nint BinaryPathName;
        public nint LoadOrderGroup;
        public uint TagId;
        public nint Dependencies;
        public nint ServiceStartName;
        public nint DisplayName;
    }

    /// <summary>SERVICE_STATUS (28 bytes), filled by ControlService.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    /// <summary>Returns 0 on failure. Close with <see cref="CloseServiceHandle"/>.</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true)]
    public static unsafe partial nint OpenSCManager(char* machineName, char* databaseName, uint desiredAccess);

    /// <summary>Returns 0 on failure. Close with <see cref="CloseServiceHandle"/>.</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenService(nint scManager, string serviceName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseServiceHandle(nint handle);

    [LibraryImport("advapi32.dll", EntryPoint = "EnumServicesStatusExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumServicesStatusEx(nint scManager, int infoLevel, uint serviceType,
        uint serviceState, byte* services, uint bufferSize, uint* bytesNeeded, uint* servicesReturned,
        uint* resumeHandle, char* groupName);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool QueryServiceConfigNative(nint service, byte* config, uint bufferSize,
        uint* bytesNeeded);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool QueryServiceConfig2(nint service, uint infoLevel, byte* buffer,
        uint bufferSize, uint* bytesNeeded);

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool StartService(nint service, uint argumentCount, nint arguments);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool ControlService(nint service, uint control, ServiceStatus* status);

    // ---- advapi32: registry key timestamps (service configuration cache) -----------------------------------------

    public const nint HkeyLocalMachine = unchecked((nint)(int)0x80000002);
    public const uint KeyQueryValue = 0x0001;

    /// <summary>Returns a Win32 error code (0 = success). Close with <see cref="RegCloseKey"/>.</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegOpenKeyEx(nint key, string subKey, uint options, uint desired, out nint result);

    /// <summary>Only the last write time is asked for; every other argument is null.</summary>
    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW")]
    public static unsafe partial int RegQueryInfoKey(nint key, char* className, uint* classLength, uint* reserved,
        uint* subKeys, uint* maxSubKeyLength, uint* maxClassLength, uint* values, uint* maxValueNameLength,
        uint* maxValueLength, uint* securityDescriptorLength, long* lastWriteTime);

    [LibraryImport("advapi32.dll")]
    public static partial int RegCloseKey(nint key);

    // ---- shlwapi: indirect strings ("@%SystemRoot%\system32\x.dll,-100") ------------------------------------------

    /// <summary>Returns an HRESULT (0 = S_OK).</summary>
    [LibraryImport("shlwapi.dll", EntryPoint = "SHLoadIndirectString")]
    public static unsafe partial int SHLoadIndirectString(char* source, char* output, uint outputLength,
        nint reserved);

    // ---- wtsapi32: user sessions ----------------------------------------------------------------------------------

    public const nint WtsCurrentServerHandle = 0;

    public const int WtsInfoClassWinStationName = 6;
    public const int WtsInfoClassUserName = 5;
    public const int WtsInfoClassDomainName = 7;
    public const int WtsInfoClassClientName = 10;
    public const int WtsInfoClassSessionInfo = 24;

    /// <summary>WTS_SESSION_INFOW (24 bytes on x64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WtsSessionInfo
    {
        public uint SessionId;
        public nint WinStationName;

        /// <summary>WTS_CONNECTSTATE_CLASS.</summary>
        public int State;
    }

    /// <summary>WTSINFOW (216 bytes). Times are FILETIME (UTC); 0 = unknown.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WtsInfo
    {
        public int State;
        public uint SessionId;
        public uint IncomingBytes;
        public uint OutgoingBytes;
        public uint IncomingFrames;
        public uint OutgoingFrames;
        public uint IncomingCompressedBytes;
        public uint OutgoingCompressedBytes;
        public fixed char WinStationName[32];
        public fixed char Domain[17];
        public fixed char UserName[21];
        public long ConnectTime;
        public long DisconnectTime;
        public long LastInputTime;
        public long LogonTime;
        public long CurrentTime;
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool WTSEnumerateSessions(nint server, uint reserved, uint version,
        WtsSessionInfo** sessions, uint* count);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool WTSQuerySessionInformation(nint server, uint sessionId, int infoClass,
        void** buffer, uint* bytesReturned);

    [LibraryImport("wtsapi32.dll")]
    public static unsafe partial void WTSFreeMemory(void* memory);

    // ---- user32 / dwmapi: hang detection --------------------------------------------------------------------------

    public const uint GwOwner = 4;
    public const int GwlExStyle = -20;
    public const long WsExToolWindow = 0x00000080;
    public const uint DwmwaCloaked = 14;

    /// <summary>The callback returns nonzero to continue.</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    public static partial nint GetWindow(nint window, uint command);

    /// <summary>64-bit only (on 32-bit Windows this export does not exist; HELM ships x64 and arm64).</summary>
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint window, int index);

    /// <summary>Asks the window manager, without sending the window a message.</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsHungAppWindow(nint window);

    [LibraryImport("user32.dll")]
    public static unsafe partial uint GetWindowThreadProcessId(nint window, uint* processId);

    /// <summary>
    /// Reads the window text without sending WM_GETTEXT (GetWindowTextW sends it for windows of the own process,
    /// which would block on a hung thread). Returns the length without the terminator.
    /// </summary>
    [LibraryImport("user32.dll")]
    public static unsafe partial int InternalGetWindowText(nint window, char* text, int maxCount);

    /// <summary>Returns an HRESULT (0 = S_OK).</summary>
    [LibraryImport("dwmapi.dll")]
    public static unsafe partial int DwmGetWindowAttribute(nint window, uint attribute, void* value, uint size);
}
