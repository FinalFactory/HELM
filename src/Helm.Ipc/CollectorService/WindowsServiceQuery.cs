using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Helm.Ipc.CollectorService;

/// <summary>
/// Locale-independent Windows Service Control Manager status queries (works without elevation). Never parses localized
/// <c>sc.exe</c> output.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsServiceQuery
{
    public const uint ServiceStopped = 1;
    public const uint ServiceStartPending = 2;
    public const uint ServiceStopPending = 3;
    public const uint ServiceRunning = 4;

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;

    /// <summary>State of a Windows service queried through advapi32 (no elevation required).</summary>
    public readonly record struct ServiceState(bool Exists, bool IsRunning, uint CurrentState, int ProcessId);

    public static ServiceState Query(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return default;
        }

        try
        {
            var service = OpenServiceW(scm, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return default;
            }

            try
            {
                var status = new ServiceStatusProcess();
                if (!QueryServiceStatusEx(service, ScStatusProcessInfo, ref status,
                    (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
                {
                    return new ServiceState(Exists: true, IsRunning: false, 0, 0);
                }

                return new ServiceState(
                    Exists: true,
                    IsRunning: status.CurrentState == ServiceRunning,
                    CurrentState: status.CurrentState,
                    ProcessId: (int)status.ProcessId);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>Polls until the service reaches <paramref name="targetState"/> (or ceases to exist when stopping).</summary>
    public static bool WaitForState(string serviceName, uint targetState, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            var state = Query(serviceName);
            if (!state.Exists && targetState == ServiceStopped)
            {
                return true;
            }

            if (state.Exists && state.CurrentState == targetState)
            {
                return true;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            Thread.Sleep(150);
        }
    }

    /// <summary>Reads <c>ImagePath</c> and <c>ObjectName</c> from the service's registry key (readable without elevation).</summary>
    public static (string? ImagePath, string? Account) ReadRegistryConfig(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName);
            if (key is null)
            {
                return (null, null);
            }

            var imagePath = key.GetValue("ImagePath") as string;
            var account = key.GetValue("ObjectName") as string;
            return (imagePath, account);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return (null, null);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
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

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(IntPtr service, int infoLevel, ref ServiceStatusProcess buffer,
        uint bufferSize, out uint bytesNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
