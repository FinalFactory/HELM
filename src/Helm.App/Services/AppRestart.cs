using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace Helm.App.Services;

/// <summary>
/// Restarts HELM ("Restart and apply", "Restart HELM"): shuts the app down through the Avalonia lifetime, so the
/// session is disposed and the history flushed, and then starts the same executable with the same command-line
/// arguments. The new process is started only after the old one released its files.
/// </summary>
/// <remarks>The launcher and the shutdown are injectable, so tests restart nothing.</remarks>
public sealed class AppRestart
{
    private readonly string? _executable;
    private readonly IReadOnlyList<string> _arguments;
    private readonly Action<string, IReadOnlyList<string>> _launch;
    private readonly Func<Action, bool> _shutdown;

    /// <param name="executable">The program to start, or null when it is unknown (restart unavailable).</param>
    /// <param name="arguments">Its command-line arguments.</param>
    /// <param name="launch">Starts a process.</param>
    /// <param name="shutdown">
    /// Shuts the app down and runs the callback once it has exited; returns false when the shutdown was cancelled
    /// (the callback must then never run).
    /// </param>
    public AppRestart(string? executable, IReadOnlyList<string> arguments, Action<string, IReadOnlyList<string>> launch,
        Func<Action, bool> shutdown)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(shutdown);
        _executable = string.IsNullOrEmpty(executable) ? null : executable;
        _arguments = arguments;
        _launch = launch;
        _shutdown = shutdown;
    }

    /// <summary>False when the executable is unknown; the UI then hides the restart buttons.</summary>
    public bool IsAvailable => _executable is not null;

    /// <summary>A restart was requested and the app is shutting down.</summary>
    public bool IsRestarting { get; private set; }

    /// <summary>The program that is started again.</summary>
    public string? Executable => _executable;

    public IReadOnlyList<string> Arguments => _arguments;

    /// <summary>Restarts the app of the current process (the Avalonia desktop lifetime).</summary>
    public static AppRestart ForCurrentProcess()
    {
        var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var (executable, arguments) = CommandLine(Environment.ProcessPath, Environment.GetCommandLineArgs(),
            lifetime?.Args);
        return new AppRestart(executable, arguments, StartProcess, ShutdownDesktop);
    }

    /// <summary>
    /// The program and arguments that start this app again. Under the <c>dotnet</c> host (<c>dotnet helm.dll</c>) the
    /// assembly path comes first; an apphost or a Native AOT executable starts directly.
    /// </summary>
    /// <param name="processPath"><see cref="Environment.ProcessPath"/>.</param>
    /// <param name="commandLine"><see cref="Environment.GetCommandLineArgs"/>: program first, then the arguments.</param>
    /// <param name="appArguments">The arguments the app was started with, when the lifetime knows them.</param>
    public static (string? Executable, IReadOnlyList<string> Arguments) CommandLine(string? processPath,
        IReadOnlyList<string> commandLine, IReadOnlyList<string>? appArguments)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var arguments = new List<string>();
        if (processPath is not null && commandLine.Count > 0 &&
            string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase) &&
            commandLine[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            arguments.Add(commandLine[0]);
        }

        arguments.AddRange(appArguments ?? commandLine.Skip(1));
        return (processPath, arguments);
    }

    /// <summary>
    /// Shuts the app down and starts it again. Returns false when restarting is unavailable, already under way, or
    /// the shutdown was cancelled.
    /// </summary>
    public bool Restart()
    {
        if (_executable is not { } executable || IsRestarting)
        {
            return false;
        }

        IsRestarting = true;
        if (!_shutdown(() => _launch(executable, _arguments)))
        {
            IsRestarting = false;
            return false;
        }

        return true;
    }

    private static void StartProcess(string executable, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
    }

    private static bool ShutdownDesktop(Action afterExit)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        // Exit is raised after ShutdownRequested (where the session is disposed) and after the windows closed.
        void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
        {
            desktop.Exit -= OnExit;
            afterExit();
        }

        desktop.Exit += OnExit;
        if (desktop.TryShutdown())
        {
            return true;
        }

        desktop.Exit -= OnExit;
        return false;
    }
}
