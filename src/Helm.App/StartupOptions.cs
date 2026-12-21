using Helm.Runtime.Settings;

namespace Helm.App;

/// <summary>Command line of the app.</summary>
/// <param name="Demo"><c>--demo</c>: synthetic data instead of the live collector.</param>
/// <param name="StartupTracePath">
/// File that receives the time from process start to the first rendered frame, from the
/// <see cref="TraceVariable"/> environment variable; null to skip the measurement.
/// </param>
internal sealed record StartupOptions(bool Demo, string? StartupTracePath)
{
    public const string TraceVariable = "HELM_STARTUP_TRACE";

    /// <summary>
    /// Environment variable that overrides the <c>display.renderer</c> setting (for testing): <c>gpu</c>, or <c>cpu</c>
    /// / <c>software</c>.
    /// </summary>
    public const string RendererVariable = "HELM_RENDERER";

    public const string Usage = """
        helm: HELM system monitor.

        Usage: helm [options]
          --demo            synthetic data (no collector, nothing is sampled)
          --collector       "with UI" run mode: start helm-collector next to the app instead of sampling in-process
          --in-process      sample inside the app even if a collector is running
          --socket <path>   connect to (or start) the collector at this socket
          --page <key>      open this page first (overview, processes, performance, network, storage,
                            services, startup, users, hardware, history, incidents, power, settings)

        Environment:
          HELM_RENDERER=gpu|cpu   Windows: overrides the display.renderer setting (default: CPU, which uses
                                  ~100 MB less memory)
          HELM_STARTUP_TRACE=f    append the time to the first frame to file f
          HELM_PERF_LOG=f         append the UI's CPU, memory, allocation and drawing costs to file f every 5 s
        """;

    /// <summary>
    /// <c>--collector</c>: with the run mode "with UI", start <c>helm-collector</c> as a child process and connect to it
    /// instead of sampling in-process.
    /// </summary>
    public bool StartCollector { get; init; }

    /// <summary><c>--in-process</c>: sample inside the app even when a collector is running.</summary>
    public bool InProcess { get; init; }

    /// <summary><c>--socket &lt;path&gt;</c>: the collector socket to use instead of the defaults.</summary>
    public string? SocketPath { get; init; }

    /// <summary><c>--page &lt;key&gt;</c>: the page shown first instead of the Overview.</summary>
    public string? StartPage { get; init; }

    /// <summary>
    /// File that receives the UI's own resource usage every few seconds (<see cref="Diagnostics.PerfLog"/>), from the
    /// <c>HELM_PERF_LOG</c> environment variable; null (the default) to measure nothing.
    /// </summary>
    public string? PerfLogPath { get; init; }

    /// <summary>
    /// Render with the GPU (Windows: ANGLE on Direct3D) instead of Skia on the CPU: the <c>display.renderer</c>
    /// setting, or <see cref="RendererVariable"/> when set (<see cref="ResolveGpuRendering"/>). Only Windows reads it;
    /// Linux and macOS keep Avalonia's defaults.
    /// </summary>
    public bool GpuRendering { get; init; }

    /// <summary>The run mode from the settings file, read once at start; null reads it when the session is created.</summary>
    public RunMode? RunMode { get; init; }

    /// <summary>
    /// Internal flag passed when relaunching after a self-update: automatically updates any installed background
    /// collector service or login autostart whose binary is older than this build.
    /// </summary>
    public bool SyncCollector { get; init; }

    /// <summary>Arguments this version does not know, reported instead of silently ignored.</summary>
    public IReadOnlyList<string> Unknown { get; init; } = [];

    /// <summary>
    /// Whether to render with the GPU: <paramref name="variable"/> (<see cref="RendererVariable"/>) when it names a
    /// renderer (<c>gpu</c>, or <c>cpu</c> / <c>software</c>; case-insensitive), otherwise the <c>display.renderer</c>
    /// <paramref name="setting"/> (<c>gpu</c>; anything else, or no settings file, keeps the CPU renderer).
    /// </summary>
    public static bool ResolveGpuRendering(string? variable, string? setting)
    {
        var overridden = variable?.Trim();
        if (string.Equals(overridden, "gpu", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(overridden, "cpu", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(overridden, "software", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(setting?.Trim(), "gpu", StringComparison.OrdinalIgnoreCase);
    }

    public static StartupOptions Parse(IReadOnlyList<string> args, string? tracePath)
    {
        ArgumentNullException.ThrowIfNull(args);
        var options = new StartupOptions(false, string.IsNullOrWhiteSpace(tracePath) ? null : tracePath);
        var unknown = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--demo":
                    options = options with { Demo = true };
                    break;
                case "--collector":
                    options = options with { StartCollector = true };
                    break;
                case "--in-process":
                    options = options with { InProcess = true };
                    break;
                case "--page" when i + 1 < args.Count:
                    options = options with { StartPage = args[++i].ToLowerInvariant() };
                    break;
                case "--socket" when i + 1 < args.Count:
                    options = options with { SocketPath = Path.GetFullPath(args[++i]) };
                    break;
                case "--sync-collector":
                    options = options with { SyncCollector = true };
                    break;
                default:
                    unknown.Add(args[i]);
                    break;
            }
        }

        return options with { Unknown = unknown };
    }
}
