using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;

namespace Helm.App;

/// <summary>
/// Measures cold start: time from process start to the first rendered frame of the main window, appended to a file,
/// with when Avalonia was ready and when the session was (both measured from process start). Only active when the
/// <see cref="StartupOptions.TraceVariable"/> environment variable names a file.
/// </summary>
internal static class StartupTrace
{
    public static void Attach(Window window, string? path, DateTime frameworkReady, DateTime sessionReady)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (path is null)
        {
            return;
        }

        window.Opened += (_, _) =>
            // The first callback runs before the first frame is drawn, the second after it was presented.
            window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ => Write(path, frameworkReady, sessionReady)));
    }

    private static void Write(string path, DateTime frameworkReady, DateTime sessionReady)
    {
        var now = DateTime.Now;
        using var process = Process.GetCurrentProcess();
        var start = process.StartTime;
        File.AppendAllText(path, string.Create(CultureInfo.InvariantCulture,
            $"first-frame-ms={(now - start).TotalMilliseconds:F0} framework-ready-ms={(frameworkReady - start).TotalMilliseconds:F0} " +
            $"session-ready-ms={(sessionReady - start).TotalMilliseconds:F0}{Environment.NewLine}"));
    }
}
