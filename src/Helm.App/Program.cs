using Avalonia;
using Helm.App.Diagnostics;

namespace Helm.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // The settings file is read once here (a few KB): the renderer must be chosen before Avalonia starts, and the
        // session uses the same run mode.
        var settings = AppSession.LoadSettings();
        var startup = StartupOptions.Parse(args, Environment.GetEnvironmentVariable(StartupOptions.TraceVariable)) with
        {
            PerfLogPath = Environment.GetEnvironmentVariable(PerfLog.Variable),
            GpuRendering = StartupOptions.ResolveGpuRendering(
                Environment.GetEnvironmentVariable(StartupOptions.RendererVariable), settings?.Display.Renderer),
            RunMode = settings?.Collection.RunMode,
        };
        // The session (platform discovery and history file, or the collector connection) starts while Avalonia
        // initialises, instead of after it: the first frame comes that much sooner.
        var session = Task.Run(() => AppSession.Create(startup));
        return BuildAvaloniaApp(startup, session).StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Used by the XAML previewer: theme only, no session.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();

    private static AppBuilder BuildAvaloniaApp(StartupOptions startup, Task<AppSession> session) =>
        AppBuilder.Configure(() => new App(startup, session))
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // Skia on the CPU by default. Measured on Windows 11 (RTX 4090 + AMD iGPU, 1440 × 900): GPU rendering
                // (ANGLE on Direct3D) adds ~100 MB of driver memory to the process (private bytes ~185 MB against
                // ~85 MB), about the whole 150 MB budget, and delays the first frame (~320 ms against ~150 ms without
                // a session), while drawing a sample's changes costs about the same either way (~1 % of a core).
                // display.renderer = "gpu" (or HELM_RENDERER=gpu) keeps GPU rendering available, with the CPU as the
                // fallback when it fails.
                RenderingMode = startup.GpuRendering
                    ? [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
                    : [Win32RenderingMode.Software],
            })
            .LogToTrace();
}
