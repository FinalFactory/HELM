using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Helm.App.Diagnostics;
using Helm.App.ViewModels.Pages;
using Helm.App.Views;
using Helm.Ipc;
using Helm.Ipc.CollectorService;
using Helm.Runtime;

namespace Helm.App;

/// <summary>The Avalonia application. Creates the session and the main window when started as a desktop app.</summary>
public sealed class App : Application
{
    private readonly StartupOptions? _startup;
    private readonly Task<AppSession>? _sessionStart;
    private AppSession? _session;
    private MainWindow? _window;
    private int _reconnecting;

    /// <summary>For the designer and headless tests: theme only, no session and no window.</summary>
    public App()
    {
    }

    /// <param name="startup">The command line.</param>
    /// <param name="session">The session being created (on another thread, while Avalonia initialises).</param>
    internal App(StartupOptions startup, Task<AppSession> session)
    {
        _startup = startup;
        _sessionStart = session;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (_startup is not null && _sessionStart is not null &&
            ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var perfLog = PerfLog.Start(_startup.PerfLogPath);
            var frameworkReady = DateTime.Now;
            // Rethrows what creating the session threw, as creating it here did.
            _session = _sessionStart.GetAwaiter().GetResult();
            var sessionReady = DateTime.Now;
            var viewModel = _session.CreateViewModel(ReconnectSession);
            if (_startup.StartPage is { } page)
            {
                viewModel.Navigate(page);
            }

            _window = new MainWindow(viewModel);
            StartupTrace.Attach(_window, _startup.StartupTracePath, frameworkReady, sessionReady);
            desktop.MainWindow = _window;
            if (_startup.SyncCollector && !_startup.Demo)
            {
                SyncOutdatedCollectorsAfterUpdate(viewModel);
            }
            // Disposed once the app shuts down (closing the window, or a restart through AppRestart), before the
            // lifetime's Exit event: a restarted process then finds the history file released. Dispose is idempotent.
            desktop.ShutdownRequested += (_, _) => _session?.Dispose();
            desktop.Exit += (_, _) =>
            {
                _session?.Dispose();
                perfLog?.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Hot-swaps the active <see cref="AppSession"/> in-place without closing or restarting the window (for example,
    /// immediately connecting to a freshly installed or started collector service, or returning to in-process after
    /// stopping/uninstalling it).
    /// </summary>
    internal void ReconnectSession(string? collectionMessage, CollectorInstallScope? scope, bool expectRunning)
    {
        if (_startup is null || _window is null || Interlocked.CompareExchange(ref _reconnecting, 1, 0) != 0)
        {
            return;
        }

        var startup = _startup;
        _ = Task.Run(() =>
        {
            var handedToUi = false;
            try
            {
                if (scope is { } targetScope)
                {
                    var socket = targetScope == CollectorInstallScope.System
                        ? CollectorPaths.SystemSocket
                        : CollectorPaths.UserSocket;
                    WaitForSocket(socket, expectRunning, TimeSpan.FromSeconds(expectRunning ? 5 : 3));
                }

                var freshOptions = startup with { RunMode = AppSession.LoadSettings()?.Collection.RunMode, SyncCollector = false };
                var nextSession = AppSession.Create(freshOptions);
                handedToUi = true;
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (_window is null)
                        {
                            nextSession.Dispose();
                            return;
                        }

                        var oldSession = _session;
                        _session = nextSession;
                        var nextViewModel = nextSession.CreateViewModel(ReconnectSession);
                        nextViewModel.Navigate("settings");
                        if (nextViewModel.CurrentPage is SettingsPageViewModel settings)
                        {
                            settings.SelectSection("collection");
                            if (!string.IsNullOrWhiteSpace(collectionMessage))
                            {
                                settings.CollectorService.ShowStatusMessage(collectionMessage);
                            }
                        }

                        _window.DataContext = nextViewModel;
                        if (oldSession is not null)
                        {
                            // A per-user session collector shares %LOCALAPPDATA%\HELM\history.bin with an in-process
                            // session. Once the old in-process session closes the file, ask the new session collector
                            // to relaunch so it acquires on-disk history instead of staying in-memory.
                            var relaunchSessionCollector = scope == CollectorInstallScope.Session &&
                                expectRunning &&
                                oldSession.Session.Collector.Kind == CollectorKind.InProcess &&
                                nextSession.Session.Collector.Kind == CollectorKind.Remote &&
                                nextSession.Session.CanRestartCollector;
                            _ = Task.Run(() =>
                            {
                                oldSession.Dispose();
                                if (relaunchSessionCollector)
                                {
                                    nextSession.Session.RestartCollector();
                                }
                            });
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _reconnecting, 0);
                    }
                });
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Keep the current session running if reconnecting fails.
            }
            finally
            {
                if (!handedToUi)
                {
                    Interlocked.Exchange(ref _reconnecting, 0);
                }
            }
        });
    }

    private void SyncOutdatedCollectorsAfterUpdate(ViewModels.MainViewModel viewModel)
    {
        _ = Task.Run(() =>
        {
            var manager = new CollectorServiceManager();
            if (manager.BundledExecutable is null)
            {
                return;
            }

            CollectorInstallScope? updatedRunningScope = null;
            foreach (var scope in new[] { CollectorInstallScope.Session, CollectorInstallScope.System })
            {
                var status = manager.GetStatus(scope);
                if (!status.IsInstalled || !status.IsOutdated || !status.CanManage)
                {
                    continue;
                }

                var result = manager.Run(scope, CollectorServiceAction.Update, status.AcceptsChanges);
                if (result.Succeeded)
                {
                    var after = manager.GetStatus(scope);
                    if (after.IsRunning)
                    {
                        updatedRunningScope = scope;
                    }
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                viewModel.RefreshOutdatedCollector();
                if (updatedRunningScope is { } runningScope &&
                    _session?.Session.Collector.Kind == CollectorKind.InProcess)
                {
                    ReconnectSession(null, runningScope, expectRunning: true);
                }
            });
        });
    }

    private static void WaitForSocket(string socket, bool expectRunning, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            var running = File.Exists(socket) &&
                CollectorProbe.TryGetWelcome(socket, TimeSpan.FromMilliseconds(350)) is not null;
            if (running == expectRunning)
            {
                return;
            }

            Thread.Sleep(150);
        }
    }
}
