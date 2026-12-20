using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Diagnosis;
using Helm.Core.Platform;
using Helm.Core.SystemInfo;
using Helm.Platform.Windows.Diagnosis;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.SystemInfo;

/// <summary>
/// Registers the Windows System lists (services, startup items, user sessions) and UI hang detection. Each feature
/// registers on its own; one that cannot work here becomes a diagnostic and the others still register.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSystemLists
{
    public static void Register(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        TryRegister(builder, "Services", () =>
        {
            ProbeServiceManager();
            builder.AddFeature<IServiceList>(new WindowsServiceList());
            builder.AddFeature<IServiceControl>(new WindowsServiceControl());
        });

        TryRegister(builder, "Startup items", () => builder.AddFeature<IStartupItems>(new WindowsStartupItems()));

        TryRegister(builder, "User sessions", () =>
        {
            var sessions = new WindowsUserSessions();
            _ = sessions.GetSessions();
            builder.AddFeature<IUserSessions>(sessions);
        });

        TryRegister(builder, "UI hang detection", () =>
        {
            // A service runs in session 0, which has its own desktop: the user's windows are not visible from there.
            using var current = Process.GetCurrentProcess();
            if (current.SessionId == 0)
            {
                builder.AddDiagnostic(
                    "UI hang detection not available: HELM runs as a service in session 0 and cannot see the windows of logged-on users.");
                return;
            }

            builder.AddFeature<IHangDetector>(new WindowsHangDetector());
        });
    }

    /// <summary>Opens and closes the service control manager once, so a sandbox that blocks it is reported here.</summary>
    private static unsafe void ProbeServiceManager()
    {
        var manager = OpenSCManager(null, null, ScManagerConnect | ScManagerEnumerateService);
        if (manager == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        CloseServiceHandle(manager);
    }

    private static void TryRegister(PlatformBuilder builder, string what, Action register)
    {
        try
        {
            register();
        }
#pragma warning disable CA1031 // One unavailable list must not hide the others.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            builder.AddDiagnostic($"{what} not available: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
