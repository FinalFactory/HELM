using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.SystemInfo;

namespace Helm.Platform.MacOS.SystemInfo;

/// <summary>
/// Registers the macOS system lists (launchd jobs, LaunchAgents, utmpx users) and explains what macOS does not get.
/// Registration touches nothing on disk; launchctl and the plists are read when a list is asked for.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacSystemInfo
{
    internal const string HangDetectionDiagnostic =
        "Hang detection is Windows-only for now: macOS has no public API to ask whether another app's window " +
        "answers. Use \"That was slow just now\" to record an incident.";

    internal const string ServiceControlDiagnostic =
        "Service control is not available on macOS: HELM lists launchd jobs but does not start or stop them " +
        "(use launchctl kickstart/bootout).";

    internal const string LoginItemsDiagnostic =
        "Startup: Login Items from System Settings have no public API, so only LaunchAgents that run at load are " +
        "listed.";

    internal const string BinaryPlistDiagnostic =
        "Services and startup: binary property lists in the launchd folders are skipped (only XML plists are read); " +
        "their jobs show without start mode, account and command.";

    public static void Register(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = MacSystemInfoOptions.ForLiveMachine();
        builder.AddDiagnostic(HangDetectionDiagnostic);
        builder.AddDiagnostic(ServiceControlDiagnostic);
        builder.AddDiagnostic(LoginItemsDiagnostic);
        builder.AddDiagnostic(BinaryPlistDiagnostic);
        TryAdd<IServiceList>(builder, "Services", () => new MacServiceList(options));
        TryAdd<IStartupItems>(builder, "Startup items", () => new MacStartupItems(options));
        TryAdd<IUserSessions>(builder, "Users", static () => new MacUserSessions());
    }

    private static void TryAdd<TFeature>(PlatformBuilder builder, string what, Func<TFeature> create)
        where TFeature : class
    {
        try
        {
            builder.AddFeature(create());
        }
#pragma warning disable CA1031 // One failing list must not keep the others from registering.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            builder.AddDiagnostic($"{what} not available: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
