using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Helm.Platform.MacOS.SystemInfo;

// Two identical copies: src/Helm.Platform.Linux/SystemInfo/CommandRunner.cs and
// src/Helm.Platform.MacOS/SystemInfo/CommandRunner.cs differ only in the namespace line. The platform assemblies do
// not reference each other and Helm.Core makes no OS calls, so there is no shared home without a new project. Change
// both together.

/// <summary>Result of one external command: exit code and the captured output.</summary>
/// <param name="ExitCode">The process exit code, or -1 when it could not be started or timed out.</param>
/// <param name="Output">Standard output.</param>
/// <param name="Error">Standard error, or HELM's own explanation when the command did not run.</param>
internal readonly record struct CommandResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;

    public static CommandResult NotRun(string reason) => new(-1, string.Empty, reason);

    /// <summary>Standard error trimmed, or a generic sentence with the exit code when it is empty.</summary>
    public string FailureMessage(string command) =>
        Error.Trim() is { Length: > 0 } error
            ? error
            : string.Create(CultureInfo.InvariantCulture, $"{command} exited with code {ExitCode}.");
}

/// <summary>Runs an external program. Injectable so the parsers are fixture-tested on any OS.</summary>
internal interface ICommandRunner
{
    /// <summary>Runs <paramref name="executable"/> without a shell. Never throws for a failing or missing program.</summary>
    CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout);
}

/// <summary>
/// Starts the program directly (<see cref="ProcessStartInfo.ArgumentList"/>, no shell, so arguments are never
/// interpreted), captures both streams concurrently and kills it after the timeout. Only used by the on-demand system
/// lists (a page is open), never on the sampling path, so spawning a process there is acceptable.
/// </summary>
internal sealed class ProcessCommandRunner : ICommandRunner
{
    private static readonly TimeSpan StreamDrainTimeout = TimeSpan.FromSeconds(5);

    public static ProcessCommandRunner Instance { get; } = new();

    public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // Plain text even if a future systemd decides to colour non-terminal output (other programs ignore it).
        start.Environment["SYSTEMD_COLORS"] = "0";

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return CommandResult.NotRun($"{executable} could not be started: {ex.Message}");
        }

        if (process is null)
        {
            return CommandResult.NotRun($"{executable} could not be started.");
        }

        using (process)
        {
            // Nothing is ever written to stdin: close it so a program that asks for input gets EOF instead of hanging.
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // It exited between the timeout and the kill.
                }

                _ = process.WaitForExit(1000);
                return CommandResult.NotRun(string.Create(CultureInfo.InvariantCulture,
                    $"{executable} did not finish within {timeout.TotalSeconds:0} s."));
            }

            // The streams end at EOF, which a child that inherited them (none expected) could delay: bounded.
            if (!Task.WaitAll([output, error], StreamDrainTimeout))
            {
                return CommandResult.NotRun($"{executable} exited but its output did not close.");
            }

            return new CommandResult(process.ExitCode, output.GetAwaiter().GetResult(),
                error.GetAwaiter().GetResult());
        }
    }
}
