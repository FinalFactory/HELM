using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Helm.App.ViewModels;
using Helm.App.Views;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Shell;

/// <summary>The real window over a <see cref="RecordingSession"/>, with a recording restart and a manual toast timer.</summary>
internal sealed class ShellFixture : IDisposable
{
    public ShellFixture(HelmSettings? settings = null, int width = 1440, int height = 900,
        RecordingSession? session = null)
    {
        Session = session ?? new RecordingSession(settings: settings);
        Restart = new TestRestart();
        ViewModel = new MainViewModel(Session, null, Restart.Restart, Schedule, background: TestData.Inline);
        Window = new MainWindow(ViewModel) { Width = width, Height = height };
        Window.Show();
        Pump();
    }

    public RecordingSession Session { get; }

    public TestRestart Restart { get; }

    public MainViewModel ViewModel { get; }

    public MainWindow Window { get; }

    /// <summary>Toast timers that were started, newest last.</summary>
    public List<Action> Timers { get; } = [];

    public T Find<T>(string name)
        where T : Control =>
        Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ??
        throw new InvalidOperationException($"No {typeof(T).Name} named {name}.");

    public IEnumerable<T> All<T>()
        where T : Visual =>
        Window.GetVisualDescendants().OfType<T>();

    public void Click(Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
        Window.MouseMove(center);
        Window.MouseDown(center, MouseButton.Left);
        Window.MouseUp(center, MouseButton.Left);
        Pump();
    }

    public void Key(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Pump();
    }

    public void Type(string text)
    {
        Window.KeyTextInput(text);
        Pump();
    }

    public void Advance(int seconds)
    {
        Session.Advance(seconds);
        Pump();
    }

    public static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    public string Save(string name) => Screenshots.Save(Window, name);

    public void Dispose()
    {
        Window.Close();
        ViewModel.Dispose();
        Session.Dispose();
    }

    private NoTimer Schedule(TimeSpan delay, Action action)
    {
        Timers.Add(action);
        return new NoTimer();
    }

    private sealed class NoTimer : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
