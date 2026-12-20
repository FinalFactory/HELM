using System.Diagnostics;
using Helm.App.DesignData;
using Helm.App.ViewModels;
using Helm.Ipc;
using Helm.Ipc.Client;
using Helm.Ipc.CollectorService;
using Helm.Ipc.Security;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App;

/// <summary>
/// The session the app shows and how the status bar names it. Chooses where the data comes from (spec section 10,
/// docs/collector.md):
/// <list type="bullet">
/// <item>a collector that already runs (session or service) is always used: it has the history;</item>
/// <item>"with UI" (default): otherwise sample in-process, which starts fastest; with <c>--collector</c>, start
/// <c>helm-collector</c> as a child that ends with the app;</item>
/// <item>"with session": start a collector that outlives the app if none runs;</item>
/// <item>"always on": the service should be running; without it, sample in-process and say so.</item>
/// </list>
/// Anything that fails falls back to the in-process session, so the app always shows live data.
/// <para>
/// Before the app trusts a collector at a default socket it checks who it is (<see cref="CollectorIdentity"/>): the
/// per-user socket must belong to a collector of this user, the system socket to the system service. Another user
/// could otherwise bind a socket in a folder they can write and pose as the collector (show invented values, receive
/// this user's settings and actions). A refused collector is skipped with a note in the status bar. A socket given
/// with <c>--socket</c> is the user's explicit choice and is not checked.
/// </para>
/// </summary>
internal sealed class AppSession : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CollectorStartTimeout = TimeSpan.FromSeconds(5);

    private MainViewModel? _viewModel;
    private int _disposed;

    private AppSession(IHelmSession session, string? collectorNote)
    {
        Session = session;
        CollectorNote = collectorNote;
    }

    public IHelmSession Session { get; }

    /// <summary>
    /// Why the app samples in-process although the settings asked for a collector ("service not running",
    /// "collector not started: …"); null when it got what was asked for. The status bar shows it.
    /// </summary>
    public string? CollectorNote { get; }

    public static AppSession Create(StartupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Demo)
        {
            return new AppSession(new FakeSession(new FakeSessionOptions { AutoTick = true, Scripted = true }), null);
        }

        if (options.InProcess)
        {
            return InProcess(null);
        }

        var runMode = options.RunMode ?? LoadSettings()?.Collection.RunMode ?? RunMode.WithUi;
        var sockets = options.SocketPath is { } socket
            ? [(socket, (CollectorScope?)null)]
            : runMode == RunMode.AlwaysOn
                ? new[] { Default(CollectorPaths.SystemSocket), Default(CollectorPaths.UserSocket) }
                : [Default(CollectorPaths.UserSocket), Default(CollectorPaths.SystemSocket)];

        // A running collector always wins: it has the history.
        if (ConnectToRunning(sockets, ProbeTimeout, out var refusal) is { } running)
        {
            return Remote(running);
        }

        var startMode = runMode switch
        {
            RunMode.WithSession => RunMode.WithSession,
            RunMode.WithUi when options.StartCollector => RunMode.WithUi,
            _ => (RunMode?)null,
        };
        if (startMode is not { } mode)
        {
            return InProcess(refusal ?? (runMode == RunMode.AlwaysOn ? "service not running" : null));
        }

        var target = options.SocketPath ?? CollectorPaths.UserSocket;
        var targetScope = options.SocketPath is null ? CollectorScope.User : (CollectorScope?)null;
        return StartCollector(mode, target, targetScope, out var problem) is { } started
            ? Remote(started)
            : InProcess(refusal ?? "collector not started: " + problem);
    }

    /// <summary>
    /// Connects to the first collector that answers at one of <paramref name="sockets"/> and passes the identity check
    /// for its scope (null scope: not checked). A socket file that does not exist is skipped without a probe.
    /// </summary>
    /// <param name="sockets">Socket paths in order of preference, with the scope expected behind each.</param>
    /// <param name="timeout">Connect and handshake time per socket.</param>
    /// <param name="refusal">
    /// Why a collector that answered was not trusted (the first one), for the status bar; null when none was refused.
    /// </param>
    internal static RemoteSession? ConnectToRunning(IEnumerable<(string Path, CollectorScope? Scope)> sockets,
        TimeSpan timeout, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        refusal = null;
        foreach (var (path, scope) in sockets)
        {
            if (scope is { } expected)
            {
                if (!File.Exists(path))
                {
                    continue; // nothing listens there
                }

                // CollectorIdentity.Verify in its two steps, so "nobody answers" is not reported as a refusal.
                var file = CollectorIdentity.VerifySocketFile(path, expected);
                if (!file.Trusted)
                {
                    refusal ??= Refused(path, file.Reason);
                    continue;
                }

                if (CollectorProbe.TryGetWelcome(path, timeout, "helm identity check") is not { } welcome)
                {
                    continue;
                }

                var role = CollectorIdentity.VerifyWelcome(welcome, expected);
                if (!role.Trusted)
                {
                    refusal ??= Refused(path, role.Reason);
                    continue;
                }
            }

            // The session repeats the check on every connect and reconnect (the socket may be replaced later).
            if (TryConnect(path, scope, timeout, out _) is { } session)
            {
                return session;
            }
        }

        return null;
    }

    private static (string Path, CollectorScope? Scope) Default(string path) => (path, CollectorIdentity.ScopeOf(path));

    private static string Refused(string path, string reason) =>
        $"{MainViewModel.UntrustedCollectorNote} at {path}: {reason}";

    public MainViewModel CreateViewModel(Action<string?, CollectorInstallScope?, bool>? reconnectSession = null) =>
        _viewModel = new MainViewModel(Session, collectorNote: CollectorNote, reconnectSession: reconnectSession);

    /// <summary>Idempotent: the app disposes on shutdown request and again on exit.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _viewModel?.Dispose();
        Session.Dispose();
    }

    private static AppSession Remote(RemoteSession session) => new(session, null);

    private static AppSession InProcess(string? note) => new(LocalSession.Start(new LocalSessionOptions()), note);

    /// <summary>The settings file, or null when it is missing or invalid (the defaults apply then).</summary>
    internal static HelmSettings? LoadSettings()
    {
        using var store = new SettingsStore(SettingsStore.DefaultPath);
        return store.TryLoad().Settings;
    }

    private static RemoteSession? TryConnect(string socketPath, CollectorScope? scope, TimeSpan timeout,
        out string? error) =>
        RemoteSession.TryConnect(new RemoteSessionOptions
        {
            SocketPath = socketPath,
            ConnectTimeout = timeout,
            ClientName = $"helm (pid {Environment.ProcessId})",
            ExpectedScope = scope,
        }, out error);

    /// <summary>
    /// Starts <c>helm-collector</c> and connects once it listens. "With UI" passes this process's id, so the collector
    /// exits with the app; "with session" leaves it running after the app closes.
    /// </summary>
    private static RemoteSession? StartCollector(RunMode mode, string socketPath, CollectorScope? scope,
        out string? problem)
    {
        if (CollectorLaunch.FindExecutable() is not { } executable)
        {
            problem = $"{CollectorLaunch.ExecutableName} not found next to the app (or set {CollectorLaunch.ExecutableVariable})";
            return null;
        }

        using var process = CollectorLaunch.Start(executable, mode, socketPath,
            mode == RunMode.WithUi ? Environment.ProcessId : null, out problem);
        if (process is null)
        {
            return null;
        }

        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < CollectorStartTimeout)
        {
            if (TryConnect(socketPath, scope, ProbeTimeout, out problem) is { } session)
            {
                return session;
            }

            if (process.HasExited)
            {
                problem = $"helm-collector exited with code {process.ExitCode} (see {CollectorPaths.LogFileName} in " +
                    $"{HelmPaths.StateDirectory})";
                return null;
            }

            Thread.Sleep(50);
        }

        problem = $"helm-collector did not answer within {CollectorStartTimeout.TotalSeconds:F0} s";
        return null;
    }
}
