using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

namespace Helm.App.Tests;

/// <summary>Saves rendered headless frames to artifacts/ui-screenshots/&lt;test name&gt;.png for visual review.</summary>
internal static class Screenshots
{
    public static string Directory { get; } = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-screenshots");

    public static string Save(TopLevel window, [CallerMemberName] string name = "")
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame() ??
            throw new InvalidOperationException("No frame was rendered (is UseHeadlessDrawing off?).");
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, name + ".png");
        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        return path;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "HELM.slnx")))
            {
                return directory.FullName;
            }
        }

        return AppContext.BaseDirectory;
    }
}
