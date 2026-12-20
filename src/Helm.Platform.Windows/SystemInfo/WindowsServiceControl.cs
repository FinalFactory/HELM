using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.SystemInfo;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.SystemInfo;

/// <summary>
/// Starts and stops Windows services. Each call opens the service with only the right it needs; most services grant
/// start and stop to administrators only, so without elevation this fails with the OS message ("Access is denied.").
/// A start or stop that the service accepted returns true while the service is still starting or stopping.
/// </summary>
/// <remarks>Stateless and thread-safe.</remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsServiceControl : IServiceControl
{
    // Service key names are at most 256 characters and cannot contain '/' or '\'.
    private const int MaxNameLength = 256;

    public bool TryStart(string name, out string? failure) => Control(name, start: true, out failure);

    public bool TryStop(string name, out string? failure) => Control(name, start: false, out failure);

    private static bool Control(string name, bool start, out string? failure)
    {
        var action = start ? "start" : "stop";
        if (!IsValidName(name))
        {
            failure = "Cannot " + action + " the service: the name is not a valid service name.";
            return false;
        }

        var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0)
        {
            failure = Describe(action, name, Marshal.GetLastPInvokeError());
            return false;
        }

        try
        {
            var service = OpenService(manager, name, (start ? ServiceStart : ServiceStop) | ServiceQueryStatus);
            if (service == 0)
            {
                failure = Describe(action, name, Marshal.GetLastPInvokeError());
                return false;
            }

            try
            {
                ServiceStatus status;
                var ok = start ? StartService(service, 0, 0) : ControlService(service, ServiceControlStop, &status);
                if (!ok)
                {
                    failure = Describe(action, name, Marshal.GetLastPInvokeError());
                    return false;
                }

                failure = null;
                return true;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    internal static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength && name.AsSpan().IndexOfAny("/\\\0") < 0;

    /// <summary>"Cannot stop service RpcSs: Access is denied." with the OS message in the user's language.</summary>
    internal static string Describe(string action, string name, int error)
    {
        var message = Marshal.GetPInvokeErrorMessage(error).Trim();
        if (message.Length == 0)
        {
            message = string.Create(CultureInfo.InvariantCulture, $"Windows error {error}");
        }

        // Some localized system messages have no closing period ("Zugriff verweigert").
        if (!message.EndsWith('.') && !message.EndsWith('!'))
        {
            message += ".";
        }

        var text = string.Create(CultureInfo.InvariantCulture, $"Cannot {action} service {name}: {message}");
        return error == ErrorAccessDenied
            ? text + " Most services can only be started or stopped by an administrator."
            : text;
    }
}
