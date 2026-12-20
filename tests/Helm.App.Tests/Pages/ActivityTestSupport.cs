using System.Net;
using Avalonia;
using Helm.App.DesignData;
using Helm.App.ViewModels.Network;
using Helm.App.ViewModels.Pages;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>Sessions, schedulers and resolvers for the Network activity tests.</summary>
internal static class ActivityTestSupport
{
    public static FakeSession Session(DemoNetworkOptions? network = null, string platform = "windows",
        IReadOnlyList<string>? diagnostics = null, bool elevated = false, ManualTimeProvider? time = null,
        HelmSettings? settings = null) =>
        new(new FakeSessionOptions
        {
            Time = time ?? new ManualTimeProvider(TestData.Start),
            Network = network,
            PlatformName = platform,
            Diagnostics = diagnostics,
            Elevated = elevated,
            Settings = settings,
        });

    /// <summary>A shown page that runs its reads inline and resolves names with <paramref name="resolver"/>.</summary>
    public static ActivityPageViewModel Page(FakeSession session, IHostNameResolver? resolver = null,
        Action<Action>? background = null)
    {
        var page = new ActivityPageViewModel(session, TestData.Inline, background ?? TestData.Inline,
            resolver ?? new TableResolver());
        page.SetActive(true);
        return page;
    }

    public static DemoNetwork.DemoFirewall Firewall(FakeSession session) =>
        (DemoNetwork.DemoFirewall)session.Network.Firewall!;
}

/// <summary>Work queued instead of run, so a test can look at the state while it is pending.</summary>
internal sealed class QueuedWork
{
    private readonly Queue<Action> _queue = new();

    public int Count => _queue.Count;

    public void Post(Action action) => _queue.Enqueue(action);

    /// <summary>Runs everything queued, including work queued while running.</summary>
    public void RunAll()
    {
        while (_queue.TryDequeue(out var action))
        {
            action();
        }
    }
}

/// <summary>A resolver with fixed answers that records every lookup; addresses it does not know have no name.</summary>
internal sealed class TableResolver : IHostNameResolver
{
    private readonly Dictionary<string, string> _names;

    public TableResolver(Dictionary<string, string>? names = null)
    {
        _names = names ?? new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["142.250.185.78"] = "fake-google.test",
            ["155.133.248.39"] = "fake-steam.test",
        };
    }

    public List<IPAddress> Calls { get; } = [];

    /// <summary>When set, lookups wait for it (pending names).</summary>
    public TaskCompletionSource? Gate { get; set; }

    public async Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellation)
    {
        lock (Calls)
        {
            Calls.Add(address);
        }

        if (Gate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        return _names.TryGetValue(address.ToString(), out var name) ? name : null;
    }
}

/// <summary>The real window on the Network activity page, with reads run inline and the demo's host names.</summary>
internal sealed class ActivityWindow : IDisposable
{
    public ActivityWindow(FakeSession session, double width = 1440, double height = 900)
    {
        Session = session;
        ViewModel = new Helm.App.ViewModels.MainViewModel(session, background: TestData.Inline);
        Window = new Helm.App.Views.MainWindow(ViewModel) { Width = width, Height = height };
        Window.Show();
        ViewModel.Navigate("activity");
        Pump();
        Pump();
    }

    public FakeSession Session { get; }

    public Helm.App.ViewModels.MainViewModel ViewModel { get; }

    public Helm.App.Views.MainWindow Window { get; }

    public ActivityPageViewModel Page => (ActivityPageViewModel)ViewModel.CurrentPage!;

    public T Find<T>(string name)
        where T : Avalonia.Controls.Control =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(Window).OfType<T>()
            .FirstOrDefault(c => c.Name == name && c.IsEffectivelyVisible) ??
        throw new InvalidOperationException($"No visible {typeof(T).Name} named {name}.");

    public void Click(Avalonia.Controls.Control control)
    {
        var center = control.TranslatePoint(
            new Avalonia.Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(Window, center);
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(Window, center, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(Window, center, Avalonia.Input.MouseButton.Left);
        Pump();
    }

    /// <summary>The control lies fully inside the window.</summary>
    public bool Fits(Avalonia.Controls.Control control)
    {
        var bottomRight = control.TranslatePoint(new Avalonia.Point(control.Bounds.Width, control.Bounds.Height),
            Window)!.Value;
        return bottomRight.X <= Window.Width + 0.5 && bottomRight.Y <= Window.Height + 0.5;
    }

    public static void Pump()
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    public void Dispose()
    {
        Window.Close();
        ViewModel.Dispose();
        Session.Dispose();
    }
}
