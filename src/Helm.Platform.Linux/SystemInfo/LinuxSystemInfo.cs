using Helm.Core.Platform;
using Helm.Core.SystemInfo;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Registers the Linux system lists (services, startup items, user sessions) and explains what is missing.
/// Registration only checks files; nothing is spawned until a list is asked for.
/// </summary>
internal static class LinuxSystemInfo
{
    internal const string HangDetectionDiagnostic =
        "Hang detection is Windows-only for now: Linux has no portable way to ask the compositor whether a window " +
        "answers. Stall incidents on Linux come from PSI pressure and \"That was slow just now\".";

    /// <summary>
    /// Registers the lists for the backend's roots (<see cref="LinuxSystemInfoOptions.ForPlatform"/>): the live
    /// machine by default, a captured tree's <c>run</c>, <c>etc</c> and home directory in tests, with no live data
    /// mixed in.
    /// </summary>
    public static void Register(PlatformBuilder builder, LinuxPlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        Register(builder, LinuxSystemInfoOptions.ForPlatform(options));
    }

    internal static void Register(PlatformBuilder builder, LinuxSystemInfoOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.AddDiagnostic(HangDetectionDiagnostic);

        // systemd's own test (sd_booted): the directory exists only while systemd is PID 1.
        var systemd = Directory.Exists(Path.Combine(options.RunRoot, "systemd", "system"));
        var systemctlPath = options.UseSystemctl ? options.SystemctlPath ?? Systemctl.Find(File.Exists) : null;
        Systemctl? userSystemctl = null;
        if (!systemd)
        {
            builder.AddDiagnostic("Services not available: systemd is not running (no /run/systemd/system; " +
                "containers and non-systemd init systems), so there is no service manager HELM can list. " +
                "Startup items come from autostart files only.");
        }
        else if (!options.UseSystemctl)
        {
            builder.AddDiagnostic("Services not available: the run directory " + options.RunRoot + " is not the " +
                "live /run, and systemctl would list the running machine's services instead.");
        }
        else if (systemctlPath is null)
        {
            builder.AddDiagnostic("Services not available: systemd is running but systemctl was not found in " +
                string.Join(", ", Systemctl.KnownPaths) + ".");
        }
        else
        {
            var systemctl = new Systemctl(options.Commands, systemctlPath);
            _ = TryAdd<IServiceList>(builder, "Services", () => new SystemdServiceList(systemctl));
            _ = TryAdd<IServiceControl>(builder, "Service control", () => new SystemdServiceControl(systemctl));
            userSystemctl = new Systemctl(options.Commands, systemctlPath, user: true);
        }

        _ = TryAdd<IStartupItems>(builder, "Startup items", () => new LinuxStartupItems(options, userSystemctl));

        if (UtmpLayout.For(options.Architecture) is not { } layout)
        {
            builder.AddDiagnostic($"Users not available: the utmp record layout of {options.Architecture} is not " +
                "known (supported: x64, arm64).");
        }
        else if (TryAdd<IUserSessions>(builder, "Users", () => new UtmpUserSessions(options, layout)) &&
                 UtmpUserSessions.FindFile(options) is null)
        {
            builder.AddDiagnostic("Users: no /run/utmp, so the list is empty. This system does not record logins " +
                "in utmp (containers, or distributions that rely on systemd-logind only).");
        }
    }

    private static bool TryAdd<TFeature>(PlatformBuilder builder, string what, Func<TFeature> create)
        where TFeature : class
    {
        try
        {
            builder.AddFeature(create());
            return true;
        }
#pragma warning disable CA1031 // One failing list must not keep the others (or the sensors) from registering.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            builder.AddDiagnostic($"{what} not available: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
