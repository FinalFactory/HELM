using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Helm.Platform.Windows.Tests.Diagnosis;

/// <summary>
/// A visible, non-activating top-level window far off-screen, owned by its own thread. While <see cref="Hang"/> is
/// in effect the thread sleeps without reading messages, which is what a hung application does.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class HungWindowThread : IDisposable
{
    private const uint WsOverlappedWindow = 0x00CF0000;
    private const uint WsExNoActivate = 0x08000000;
    private const int SwShowNoActivate = 4;
    private const uint PmRemove = 0x0001;

    private readonly ManualResetEventSlim _created = new();
    private readonly ManualResetEventSlim _hang = new();
    private readonly ManualResetEventSlim _resume = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    public HungWindowThread(string title)
    {
        Title = title;
        _thread = new Thread(Run) { IsBackground = true, Name = "Hung window test" };
        _thread.Start();
        if (!_created.Wait(TimeSpan.FromSeconds(10)) || Window == 0)
        {
            throw new InvalidOperationException("The test window was not created.");
        }
    }

    public string Title { get; }

    public nint Window { get; private set; }

    /// <summary>Stops reading messages until <see cref="Resume"/>.</summary>
    public void Hang() => _hang.Set();

    public void Resume()
    {
        _hang.Reset();
        _resume.Set();
    }

    public void Dispose()
    {
        _stop = true;
        Resume();
        _thread.Join(TimeSpan.FromSeconds(10));
        _created.Dispose();
        _hang.Dispose();
        _resume.Dispose();
    }

    private void Run()
    {
        Window = CreateWindowEx(WsExNoActivate, "STATIC", Title, WsOverlappedWindow, -20000, -20000, 240, 120, 0, 0,
            0, 0);
        if (Window != 0)
        {
            ShowWindow(Window, SwShowNoActivate);
        }

        _created.Set();
        while (!_stop && Window != 0)
        {
            if (_hang.IsSet)
            {
                // Sleeping without a message wait: the window manager marks the window hung after 5 s.
                _resume.Wait();
                _resume.Reset();
            }

            Pump();
            Thread.Sleep(10);
        }

        if (Window != 0)
        {
            DestroyWindow(Window);
            Pump();
        }
    }

    private static unsafe void Pump()
    {
        var message = stackalloc byte[64]; // MSG is 48 bytes on x64.
        while (PeekMessage(message, 0, 0, 0, PmRemove))
        {
            TranslateMessage(message);
            DispatchMessage(message);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x,
        int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool PeekMessage(byte* message, nint window, uint filterMin, uint filterMax,
        uint remove);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool TranslateMessage(byte* message);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static unsafe partial nint DispatchMessage(byte* message);
}
