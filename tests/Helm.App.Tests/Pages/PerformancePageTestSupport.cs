using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.DesignData;
using Helm.App.ViewModels;
using Helm.App.Views;
using Helm.Core.History;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

/// <summary>
/// A <see cref="FakeSession"/> that counts on-demand requests and their disposal, so tests can prove that a page
/// releases every token it took. Everything else is forwarded.
/// </summary>
internal sealed class RequestCountingSession(FakeSession inner) : IHelmSession
{
    private readonly Dictionary<SensorId, int> _active = [];

    public FakeSession Inner { get; } = inner;

    public int RequestCount { get; private set; }

    public int DisposeCount { get; private set; }

    /// <summary>Tokens taken and not yet disposed, per sensor.</summary>
    public IReadOnlyDictionary<SensorId, int> Active => _active;

    public int ActiveCount => _active.Values.Sum();

    public IDisposable RequestSensor(SensorId sensor)
    {
        RequestCount++;
        _active[sensor] = _active.GetValueOrDefault(sensor) + 1;
        return new Token(this, sensor, Inner.RequestSensor(sensor));
    }

    public string PlatformName => Inner.PlatformName;
    public IHostInfo? Host => Inner.Host;
    public CollectorInfo Collector => Inner.Collector;
    public SensorSnapshot Latest => Inner.Latest;

    public event Action? SampleArrived
    {
        add => Inner.SampleArrived += value;
        remove => Inner.SampleArrived -= value;
    }

    public IHistoryReader History => Inner.History;
    public ProcessSnapshot Processes => Inner.Processes;

    public event Action? ProcessesUpdated
    {
        add => Inner.ProcessesUpdated += value;
        remove => Inner.ProcessesUpdated -= value;
    }

    public IProcessHistory ProcessHistory => Inner.ProcessHistory;

    public bool ProcessesVisible
    {
        get => Inner.ProcessesVisible;
        set => Inner.ProcessesVisible = value;
    }

    public IProcessControl? ProcessControl => Inner.ProcessControl;
    public void SetInteractive(bool interactive) => Inner.SetInteractive(interactive);
    public void SampleNow() => Inner.SampleNow();
    public IReadOnlyList<ProviderStatus> GetProviderStatuses() => Inner.GetProviderStatuses();
    public SamplerStatistics GetStatistics() => Inner.GetStatistics();
    public IReadOnlyList<string> Diagnostics => Inner.Diagnostics;
    public ResourceUsage GetResourceUsage() => Inner.GetResourceUsage();
    public IReadOnlyList<ModuleState> Modules => Inner.Modules;
    public ModuleApplyResult ApplyModules(IReadOnlyDictionary<string, bool> enabled) => Inner.ApplyModules(enabled);
    public HelmSettings Settings => Inner.Settings;

    public event Action? SettingsChanged
    {
        add => Inner.SettingsChanged += value;
        remove => Inner.SettingsChanged -= value;
    }

    public SettingsApplyResult ApplySettings(HelmSettings settings) => Inner.ApplySettings(settings);
    public IReadOnlyList<AlertEvent> Alerts => Inner.Alerts;

    public event Action<AlertEvent>? AlertChanged
    {
        add => Inner.AlertChanged += value;
        remove => Inner.AlertChanged -= value;
    }

    public void Dispose() => Inner.Dispose();

    private sealed class Token(RequestCountingSession owner, SensorId sensor, IDisposable inner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner.DisposeCount++;
            owner._active[sensor]--;
            if (owner._active[sensor] == 0)
            {
                owner._active.Remove(sensor);
            }

            inner.Dispose();
        }
    }
}

/// <summary>Builds sessions for the page tests and advances their clock.</summary>
internal static class PerformanceTestData
{
    public static FakeSession Session(ManualTimeProvider? time = null, IReadOnlySet<SensorRole>? missing = null,
        bool battery = true) =>
        new(new FakeSessionOptions
        {
            Time = time ?? new ManualTimeProvider(TestData.Start),
            MissingRoles = missing,
            Battery = battery,
        });

    /// <summary>Moves the clock and takes one sample per second.</summary>
    public static void Advance(ManualTimeProvider time, FakeSession session, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            session.Tick();
        }
    }

    public static SensorDescriptor Sensor(FakeSession session, string id) =>
        session.Latest.Catalog.TryGetSensor(new SensorId(id), out var sensor)
            ? sensor
            : throw new InvalidOperationException("No sensor " + id);
}

/// <summary>The real main window at 1440 × 900 on the headless Skia renderer, opened on one page.</summary>
internal sealed class PerformanceWindow : IDisposable
{
    public PerformanceWindow(string page, bool battery = true, IReadOnlySet<SensorRole>? missing = null)
    {
        Time = new ManualTimeProvider(TestData.Start);
        Session = PerformanceTestData.Session(Time, missing, battery);
        ViewModel = new MainViewModel(Session);
        Window = new MainWindow(ViewModel) { Width = 1440, Height = 900 };
        Window.Show();
        ViewModel.Navigate(page);
        Pump();
    }

    public ManualTimeProvider Time { get; }
    public FakeSession Session { get; }
    public MainViewModel ViewModel { get; }
    public MainWindow Window { get; }

    public T Find<T>(string name)
        where T : Control =>
        Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ??
        throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");

    public void Click(Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
        Window.MouseMove(center);
        Window.MouseDown(center, MouseButton.Left);
        Window.MouseUp(center, MouseButton.Left);
        Pump();
    }

    public void Advance(int seconds)
    {
        PerformanceTestData.Advance(Time, Session, seconds);
        Pump();
    }

    /// <summary>The bottom-right corner of a control in window coordinates.</summary>
    public Point BottomRight(Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), Window)!.Value;

    public static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    public void Dispose()
    {
        Window.Close();
        ViewModel.Dispose();
        Session.Dispose();
    }
}
