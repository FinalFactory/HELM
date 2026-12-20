using Helm.Platform.Linux.SystemInfo;

namespace Helm.Platform.Linux.Tests.SystemInfo;

/// <summary>
/// An <see cref="ICommandRunner"/> that answers from a script: the first rule whose argument list contains all of its
/// words wins. Unmatched commands fail like a missing program. Every call is recorded.
/// </summary>
internal sealed class ScriptedRunner : ICommandRunner
{
    private readonly List<(string[] Words, Func<IReadOnlyList<string>, CommandResult> Answer)> _rules = [];

    public List<(string Executable, string[] Arguments)> Calls { get; } = [];

    public ScriptedRunner On(string[] words, CommandResult result) => On(words, _ => result);

    public ScriptedRunner On(string[] words, Func<IReadOnlyList<string>, CommandResult> answer)
    {
        _rules.Add((words, answer));
        return this;
    }

    public ScriptedRunner OnOutput(string[] words, string output) => On(words, new CommandResult(0, output, string.Empty));

    public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        Calls.Add((executable, [.. arguments]));
        foreach (var (words, answer) in _rules)
        {
            if (words.All(arguments.Contains))
            {
                return answer(arguments);
            }
        }

        return CommandResult.NotRun("not scripted: " + string.Join(' ', arguments));
    }
}

/// <summary>Paths of the captured system-info fixtures.</summary>
internal static class SystemInfoFixtures
{
    public static string PathOf(params string[] parts) =>
        Path.Combine([AppContext.BaseDirectory, "Fixtures", "systeminfo", .. parts]);

    public static string Text(params string[] parts) => File.ReadAllText(PathOf(parts));

    /// <summary>A runner that answers the three systemctl listings with the systemd 255 capture.</summary>
    public static ScriptedRunner CapturedSystemd() => new ScriptedRunner()
        .OnOutput(["list-units"], Text("systemd", "list-units.txt"))
        .OnOutput(["list-unit-files"], Text("systemd", "list-unit-files.txt"))
        .OnOutput(["show"], Text("systemd", "show.txt"));
}
