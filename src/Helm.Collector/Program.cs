using System.Diagnostics;
using System.Runtime.InteropServices;
using Helm.Ipc;
using Helm.Ipc.Security;
using Helm.Ipc.Server;
using Helm.Runtime;

namespace Helm.Collector;

/// <summary>
/// <c>helm-collector</c>: runs the sampling engine with history and alerts (<see cref="LocalSession"/>) and serves it
/// to UIs over the collector socket (<see cref="CollectorServer"/>). Exit codes: <see cref="CollectorExitCodes"/>.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var options = CollectorOptions.Parse(args, out var error);
        if (OperatingSystem.IsWindows() && (options.Foreground || options.Help || error is not null))
        {
            WindowsConsole.AttachToParent();
        }

        if (error is not null)
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine(CollectorOptions.Usage);
            return CollectorExitCodes.BadArguments;
        }

        if (options.Help)
        {
            Console.WriteLine(CollectorOptions.Usage);
            return 0;
        }

        if (options.ServiceAction is not null)
        {
            return ServiceInstaller.Execute(options);
        }

        if (options.Service && OperatingSystem.IsWindows() && WindowsService.TryRun(token => Run(options, token), out var code))
        {
            return code;
        }

        using var stop = new CancellationTokenSource();
        var registrations = new List<PosixSignalRegistration>();
        foreach (var signal in (ReadOnlySpan<PosixSignal>)[PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT])
        {
            try
            {
                registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    // Shut down in order (history flushed, socket removed) instead of being killed.
                    context.Cancel = true;
                    stop.Cancel();
                }));
            }
            catch (PlatformNotSupportedException)
            {
                // Not every signal exists on every OS.
            }
        }

        try
        {
            return Run(options, stop.Token);
        }
        finally
        {
            foreach (var registration in registrations)
            {
                registration.Dispose();
            }
        }
    }

    private static int Run(CollectorOptions options, CancellationToken stopping)
    {
        // Before anything touches it (the log first): the system state folder must belong to the service, or a user
        // who created it first could feed the service settings or redirect its writes.
        if (options.SystemWide && !SystemDirectorySecurity.TrySecure(options.StateDirectory, out var unsafeFolder))
        {
            Console.Error.WriteLine("helm-collector: not started: " + unsafeFolder);
            return CollectorExitCodes.Failed;
        }

        using var log = new RollingLog(options.EffectiveLogPath, options.Foreground ? Console.Out : null);
        var socket = options.EffectiveSocketPath;
        log.Write($"starting: role {options.Role}, socket {socket}, " +
            (Environment.IsPrivilegedProcess ? "elevated" : "not elevated"));

        if (CollectorProbe.TryGetWelcome(socket, TimeSpan.FromSeconds(1)) is { } running)
        {
            log.Write($"a collector already serves {socket} ({running.Role}, pid {running.ProcessId}); exiting");
            return CollectorExitCodes.Stopped;
        }

        InstanceLock? instance;
        try
        {
            instance = InstanceLock.TryAcquire(socket, options.SystemWide);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write($"cannot use {socket}: {ex.Message}");
            return CollectorExitCodes.Failed;
        }

        if (instance is null)
        {
            if (options.Service)
            {
                // Nobody answers on the socket, yet the lock is held: under the service manager that is a failure, so
                // its recovery actions start the service again instead of leaving it stopped.
                log.Write("the instance lock is held but no collector answers on the socket; failing so the service manager retries");
                return CollectorExitCodes.Failed;
            }

            log.Write("another collector is starting on the same socket; exiting");
            return CollectorExitCodes.Stopped;
        }

        var supervisor = CollectorRestart.DetectSupervisor();
        var restartMode = CollectorRestart.ModeFor(options, supervisor);
        if (supervisor is not null)
        {
            log.Write($"supervised by {supervisor}");
        }

        int code;
        using (instance)
        {
            code = Serve(options, socket, log, restartMode, stopping);
        }

        if (code == CollectorExitCodes.Restart)
        {
            // The socket is gone and the lock released: a new collector can take over.
            if (restartMode == RestartMode.Supervisor)
            {
                log.Write($"restarting: exiting with code {code} so {supervisor} starts a new collector");
            }
            else if (Environment.ProcessPath is not { } executable)
            {
                log.Write("restart failed: the path of this program is unknown");
                return CollectorExitCodes.Failed;
            }
            else if (CollectorLaunch.Relaunch(executable, options.Arguments, out var error) is { } successor)
            {
                log.Write($"restarting: started pid {successor.Id}");
                successor.Dispose();
            }
            else
            {
                log.Write("restart failed: " + error);
                return CollectorExitCodes.Failed;
            }
        }

        return code;
    }

    private static int Serve(CollectorOptions options, string socket, RollingLog log, RestartMode restartMode,
        CancellationToken stopping)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var restartRequested = 0;
        LocalSession session;
        try
        {
            session = LocalSession.Start(new LocalSessionOptions
            {
                // Background sampling until a UI connects and asks for more.
                Interactive = false,
                // Spec section 10: the collector keeps to its CPU budget and reports its memory against the budget.
                EnforceBudget = true,
                SettingsPath = options.EffectiveSettingsPath,
                HistoryPath = options.EffectiveHistoryPath,
            });
        }
#pragma warning disable CA1031 // Any start failure ends the process with a logged reason and exit code 1.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            log.Write($"the sampling session could not start: {ex}");
            return CollectorExitCodes.Failed;
        }

        using (session)
        {
            foreach (var diagnostic in session.Diagnostics)
            {
                log.Write("diagnostic: " + diagnostic);
            }

            CollectorServer server;
            try
            {
                server = new CollectorServer(session, new CollectorServerOptions
                {
                    SocketPath = socket,
                    Role = options.Role,
                    SystemWide = options.SystemWide,
                    AcceptChanges = !options.SystemWide || options.AcceptChanges,
                    Log = log.Write,
                    RestartRequested = restartMode == RestartMode.None ? null : () =>
                    {
                        Volatile.Write(ref restartRequested, 1);
                        try
                        {
                            stop.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Already stopping.
                        }
                    },
                });
                server.Start();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.Net.Sockets.SocketException or ArgumentException)
            {
                log.Write($"cannot listen on {socket}: {ex.Message}");
                return CollectorExitCodes.Failed;
            }

            using (server)
            {
                if (options.ParentProcessId is { } parent)
                {
                    WatchParent(parent, stop, log);
                }

                // New and resolved diagnostics (the budget governor slowing down, a module failing) go to the log once
                // a minute, so a collector without a window still leaves a trace of them.
                var logged = new HashSet<string>(session.Diagnostics, StringComparer.Ordinal);
                using var diagnostics = new Timer(_ => LogChangedDiagnostics(session, logged, log), null,
                    DiagnosticsLogInterval, DiagnosticsLogInterval);
                stop.Token.WaitHandle.WaitOne();
                log.Write(Volatile.Read(ref restartRequested) != 0 ? "restart requested"
                    : stopping.IsCancellationRequested ? "stop requested" : "parent exited");
            }
        }

        // The server is gone (clients disconnected, socket removed) and the session disposed (history flushed).
        log.Write("stopped");
        return Volatile.Read(ref restartRequested) != 0 && !stopping.IsCancellationRequested
            ? CollectorExitCodes.Restart
            : CollectorExitCodes.Stopped;
    }

    private static readonly TimeSpan DiagnosticsLogInterval = TimeSpan.FromMinutes(1);

    private static void LogChangedDiagnostics(LocalSession session, HashSet<string> logged, RollingLog log)
    {
        IReadOnlyList<string> current;
        try
        {
            current = session.Diagnostics;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        lock (logged)
        {
            foreach (var message in current)
            {
                if (logged.Add(message))
                {
                    log.Write("diagnostic: " + message);
                }
            }

            logged.RemoveWhere(message =>
            {
                if (current.Contains(message, StringComparer.Ordinal))
                {
                    return false;
                }

                log.Write("resolved: " + message);
                return true;
            });
        }
    }

    /// <summary>"With UI": the collector ends with the app that started it.</summary>
    private static void WatchParent(int processId, CancellationTokenSource stop, RollingLog log)
    {
        Process parent;
        try
        {
            parent = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            log.Write($"parent process {processId} is not running");
            stop.Cancel();
            return;
        }

        var thread = new Thread(() =>
        {
            using (parent)
            {
                if (OperatingSystem.IsWindows())
                {
                    // A wait on the process handle: no polling.
                    parent.WaitForExit();
                }
                else
                {
                    while (!stop.IsCancellationRequested && !parent.HasExited)
                    {
                        stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                    }
                }
            }

            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The collector stopped for another reason first.
            }
        })
        {
            IsBackground = true,
            Name = "HELM parent watch",
        };
        thread.Start();
    }
}
