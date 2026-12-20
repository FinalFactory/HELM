using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Helm.Collector;

/// <summary>
/// Runs the collector under the Windows service control manager without a hosting framework: the dispatcher calls
/// <c>ServiceMain</c>, which reports "running", runs the collector until a stop or shutdown control arrives, and
/// reports "stopped" with the exit code.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsService
{
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint StateStopped = 1;
    private const uint StateStartPending = 2;
    private const uint StateStopPending = 3;
    private const uint StateRunning = 4;
    private const uint AcceptStop = 0x1;
    private const uint AcceptShutdown = 0x4;
    private const uint ControlStop = 1;
    private const uint ControlInterrogate = 4;
    private const uint ControlShutdown = 5;
    private const uint NoError = 0;
    private const uint ErrorServiceSpecific = 1066;

    // ServiceMain and the control handler are called by the SCM without a managed context: they reach the collector
    // through these statics. There is one service per process.
    private static Func<CancellationToken, int>? _body;
    private static CancellationTokenSource? _stop;
    private static nint _statusHandle;
    private static int _exitCode;

    /// <summary>
    /// Connects to the service manager and runs <paramref name="body"/> as the service. Returns false when the process
    /// was not started by the service manager (then nothing ran).
    /// </summary>
    public static bool TryRun(Func<CancellationToken, int> body, out int exitCode)
    {
        _body = body;
        _stop = new CancellationTokenSource();
        var name = (char*)Marshal.StringToHGlobalUni("helm-collector");
        try
        {
            var table = stackalloc ServiceTableEntry[2];
            table[0] = new ServiceTableEntry { ServiceName = name, ServiceProc = &ServiceMain };
            table[1] = default;
            var ran = StartServiceCtrlDispatcherW(table);
            exitCode = _exitCode;
            return ran;
        }
        finally
        {
            Marshal.FreeHGlobal((nint)name);
        }
    }

    [UnmanagedCallersOnly]
    private static void ServiceMain(uint argc, char** argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerExW("helm-collector", &Handler, 0);
        if (_statusHandle == 0)
        {
            return;
        }

        Report(StateStartPending, NoError, 0, 3000);
        Report(StateRunning, NoError, 0, 0);
        int code;
        try
        {
            code = _body!(_stop!.Token);
        }
#pragma warning disable CA1031 // Whatever happens, the service manager must hear "stopped" with a code.
        catch (Exception)
#pragma warning restore CA1031
        {
            code = 1;
        }

        _exitCode = code;
        Report(StateStopped, code == 0 ? NoError : ErrorServiceSpecific, (uint)code, 0);
    }

    [UnmanagedCallersOnly]
    private static uint Handler(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case ControlStop:
            case ControlShutdown:
                Report(StateStopPending, NoError, 0, 10_000);
                _stop?.Cancel();
                return NoError;
            case ControlInterrogate:
                return NoError;
            default:
                // ERROR_CALL_NOT_IMPLEMENTED
                return 120;
        }
    }

    private static void Report(uint state, uint win32ExitCode, uint serviceExitCode, uint waitHint)
    {
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state is StateRunning ? AcceptStop | AcceptShutdown : 0,
            Win32ExitCode = win32ExitCode,
            ServiceSpecificExitCode = serviceExitCode,
            CheckPoint = state is StateStartPending or StateStopPending ? 1u : 0u,
            WaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, &status);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public char* ServiceName;
        public delegate* unmanaged<uint, char**, void> ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW(ServiceTableEntry* table);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint RegisterServiceCtrlHandlerExW(string serviceName,
        delegate* unmanaged<uint, uint, nint, nint, uint> handler, nint context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(nint handle, ServiceStatus* status);
}

/// <summary>Console attachment for the window-less Windows build.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsConsole
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    /// <summary>
    /// The collector is a GUI-subsystem program on Windows so autostart and child starts never open a console window.
    /// With <c>--foreground</c> from a terminal it attaches to that terminal for log output and Ctrl+C.
    /// </summary>
    public static bool AttachToParent() => AttachConsole(AttachParentProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint processId);
}
