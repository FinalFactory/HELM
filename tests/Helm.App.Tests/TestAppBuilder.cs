using Avalonia;
using Avalonia.Headless;
using Helm.App.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace Helm.App.Tests;

/// <summary>
/// Headless Avalonia with the real Skia renderer (not the headless null drawing), so tests can capture frames as PNG
/// and the embedded fonts are really shaped.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
