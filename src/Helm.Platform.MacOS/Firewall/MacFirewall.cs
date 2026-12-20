using System.Globalization;
using System.Text.RegularExpressions;
using Helm.Core.Network;
using Helm.Platform.MacOS.SystemInfo;

namespace Helm.Platform.MacOS.Firewall;

/// <summary>One entry of <c>socketfilterfw --listapps</c>.</summary>
internal sealed record ApplicationFirewallEntry(string Path, bool Blocked);

/// <summary>Parses the text <c>/usr/libexec/ApplicationFirewall/socketfilterfw</c> prints.</summary>
internal static partial class SocketFilterOutput
{
    /// <summary>
    /// <c>--getglobalstate</c>: "Firewall is enabled. (State = 1)", "Firewall is disabled. (State = 0)" or, with
    /// "block all incoming connections", State = 2. Null when the text has no state.
    /// </summary>
    public static int? ParseGlobalState(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var match = StatePattern().Match(output);
        if (match.Success)
        {
            return int.Parse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        return output.Contains("is enabled", StringComparison.OrdinalIgnoreCase) ? 1
            : output.Contains("is disabled", StringComparison.OrdinalIgnoreCase) ? 0
            : null;
    }

    /// <summary>
    /// <c>--getstealthmode</c> / <c>--getblockall</c>: "… is on" / "… enabled" versus "… is off" / "… disabled".
    /// </summary>
    public static bool? ParseSwitch(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
            output.Contains(" is off", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return output.Contains("enabled", StringComparison.OrdinalIgnoreCase) ||
            output.Contains(" is on", StringComparison.OrdinalIgnoreCase)
            ? true
            : null;
    }

    /// <summary>
    /// <c>--listapps</c>: "ALF: total number of apps = 2", then per app "1 :  /Applications/X.app" followed by a line
    /// "( Allow incoming connections )" or "( Block incoming connections )" (spacing differs between releases).
    /// </summary>
    public static IReadOnlyList<ApplicationFirewallEntry> ParseApps(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var entries = new List<ApplicationFirewallEntry>();
        string? path = null;
        foreach (var raw in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            var app = AppPattern().Match(line);
            if (app.Success)
            {
                path = app.Groups[1].Value.Trim();
                continue;
            }

            if (path is null)
            {
                continue;
            }

            if (line.Contains("Block incoming connections", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(new ApplicationFirewallEntry(path, Blocked: true));
                path = null;
            }
            else if (line.Contains("Allow incoming connections", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(new ApplicationFirewallEntry(path, Blocked: false));
                path = null;
            }
        }

        return entries;
    }

    [GeneratedRegex(@"\(\s*State\s*=\s*(\d+)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex StatePattern();

    [GeneratedRegex(@"^\d+\s*:\s+(/.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex AppPattern();
}

/// <summary>
/// Checks a program path before it is put into a command: absolute, normalized, an existing file or app bundle, and
/// free of every character that has a meaning inside an AppleScript string or a single-quoted shell word.
/// </summary>
internal static class ProgramPathValidator
{
    public const int MaximumLength = 1024;

    /// <returns>Null when valid, otherwise the reason.</returns>
    public static string? Validate(string path, Func<string, bool> fileExists, Func<string, bool> directoryExists)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(directoryExists);
        if (path.Length is 0 or > MaximumLength || path[0] != '/')
        {
            return "The program must be given as an absolute path.";
        }

        foreach (var c in path)
        {
            // ' ends a single-quoted shell word; " and \ end or escape an AppleScript string; control characters
            // (newlines above all) end commands. Nothing else has a meaning inside '…' in sh.
            if (c is '\'' or '"' or '\\' || char.IsControl(c))
            {
                return "The program path contains a character HELM does not pass to the firewall (quote, backslash " +
                    "or control character).";
            }
        }

        if (path.Contains("//", StringComparison.Ordinal) || path.Contains("/./", StringComparison.Ordinal) ||
            path.Contains("/../", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal) ||
            path.EndsWith("/.", StringComparison.Ordinal))
        {
            return "The program path must be normalized (no '.', '..' or empty segments).";
        }

        var trimmed = path.TrimEnd('/');
        var isBundle = trimmed.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && directoryExists(trimmed);
        if (!isBundle && !fileExists(trimmed))
        {
            return "The program does not exist: " + path;
        }

        return null;
    }
}

/// <summary>
/// The macOS Application Firewall (ALF) through <c>socketfilterfw</c>: state and per-application allow/block entries.
/// It filters incoming connections only, per application, so blocking a program works inbound and is refused
/// outbound with an explanation.
/// </summary>
/// <remarks>
/// <para>
/// Reading (<c>--getglobalstate</c>, <c>--getblockall</c>, <c>--getstealthmode</c>, <c>--listapps</c>) works for any
/// user. Changing needs root: a collector running as root calls <c>socketfilterfw</c> directly, otherwise HELM runs
/// it through <c>osascript -e 'do shell script "…" with administrator privileges'</c>, which shows one macOS
/// authentication prompt for both steps (<c>--add</c>, then <c>--blockapp</c>). The program path is validated by
/// <see cref="ProgramPathValidator"/> and single-quoted; commands are started without a shell
/// (<see cref="ICommandRunner"/>), so only <c>do shell script</c> sees the command line.
/// </para>
/// <para>
/// ALF has no rule names or comments, so HELM cannot recognize its own entries after a restart: entries HELM blocked
/// since it started are <see cref="FirewallRule.CreatedByHelm"/>, and <see cref="TryRemoveRule"/> removes any listed
/// entry the caller names (it only takes ids from <see cref="GetRules"/>). Blocked connections are only in the unified
/// log (<c>log show --predicate 'process == "socketfilterfw"'</c>), which HELM does not read.
/// </para>
/// Compiles and is parse-tested; untested on macOS (no Mac available). Thread-safe.
/// </remarks>
internal sealed class MacFirewall : IFirewall
{
    public const string SocketFilter = "/usr/libexec/ApplicationFirewall/socketfilterfw";
    public const string OsaScript = "/usr/bin/osascript";
    public const string RulePrefix = "alf:";

    public const string InboundOnly = "The macOS Application Firewall controls incoming connections only; outgoing " +
        "connections cannot be blocked with it.";

    public const string NoBlockedList = "Blocked connections are not listed: the Application Firewall writes them " +
        "only to the unified log.";

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    // The authentication prompt waits for the user.
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromMinutes(5);

    private readonly ICommandRunner _runner;
    private readonly bool _isRoot;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _directoryExists;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _blockedByHelm = new(StringComparer.Ordinal);

    internal MacFirewall(ICommandRunner runner, bool isRoot, Func<string, bool> fileExists,
        Func<string, bool> directoryExists)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(directoryExists);
        _runner = runner;
        _isRoot = isRoot;
        _fileExists = fileExists;
        _directoryExists = directoryExists;
    }

    /// <summary>The firewall, or null when <c>socketfilterfw</c> is missing.</summary>
    public static MacFirewall? TryCreate(ICommandRunner runner, bool isRoot) =>
        File.Exists(SocketFilter) ? new MacFirewall(runner, isRoot, File.Exists, Directory.Exists) : null;

    public FirewallInfo GetInfo()
    {
        var state = Read("--getglobalstate") is { } global ? SocketFilterOutput.ParseGlobalState(global) : null;
        var notes = new List<string> { InboundOnly };
        if (state == 2 || (Read("--getblockall") is { } blockAll && SocketFilterOutput.ParseSwitch(blockAll) is true))
        {
            notes.Add("\"Block all incoming connections\" is on: only essential system services accept connections.");
        }

        if (Read("--getstealthmode") is { } stealth && SocketFilterOutput.ParseSwitch(stealth) is true)
        {
            notes.Add("Stealth mode is on: the Mac does not answer pings or connection attempts to closed ports.");
        }

        if (!_isRoot)
        {
            notes.Add("Changing the firewall asks for an administrator password.");
        }

        notes.Add(NoBlockedList);
        return new FirewallInfo("macOS Application Firewall", state is null ? null : state > 0, CanModify: true,
            CanListBlocked: false, notes);
    }

    public IReadOnlyList<FirewallRule> GetRules()
    {
        if (Read("--listapps") is not { } output)
        {
            return [];
        }

        lock (_gate)
        {
            return [.. SocketFilterOutput.ParseApps(output).Select(entry => new FirewallRule(
                RulePrefix + entry.Path, Path.GetFileName(entry.Path.TrimEnd('/')), Enabled: true,
                FirewallDirection.Inbound, entry.Blocked ? FirewallAction.Block : FirewallAction.Allow, entry.Path,
                Protocol: null, LocalPorts: null, RemoteAddresses: null,
                CreatedByHelm: entry.Blocked && _blockedByHelm.Contains(entry.Path)))];
        }
    }

    public IReadOnlyList<BlockedConnection> GetBlockedConnections(DateTimeOffset since) => [];

    public bool TryBlockProgram(string program, FirewallDirection direction, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (direction != FirewallDirection.Inbound)
        {
            failure = InboundOnly;
            return false;
        }

        // An app's executable inside a bundle: ALF lists and blocks the bundle.
        var target = BundleOf(program) ?? program;
        failure = ProgramPathValidator.Validate(target, _fileExists, _directoryExists);
        if (failure is not null)
        {
            return false;
        }

        if (!Change([["--add", target], ["--blockapp", target]], out failure))
        {
            return false;
        }

        lock (_gate)
        {
            _blockedByHelm.Add(target);
        }

        return true;
    }

    public bool TryRemoveRule(string id, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!id.StartsWith(RulePrefix, StringComparison.Ordinal))
        {
            failure = "Not an Application Firewall entry.";
            return false;
        }

        var path = id[RulePrefix.Length..];
        failure = ProgramPathValidator.Validate(path, _fileExists, _directoryExists);
        if (failure is not null)
        {
            return false;
        }

        // Only an entry that is listed right now: the id came from GetRules.
        if (Read("--listapps") is not { } output ||
            !SocketFilterOutput.ParseApps(output).Any(e => string.Equals(e.Path, path, StringComparison.Ordinal)))
        {
            failure = "The Application Firewall has no entry for " + path + ".";
            return false;
        }

        if (!Change([["--remove", path]], out failure))
        {
            return false;
        }

        lock (_gate)
        {
            _blockedByHelm.Remove(path);
        }

        return true;
    }

    /// <summary>
    /// "/Applications/X.app/Contents/MacOS/X" → "/Applications/X.app"; null when not inside a bundle.
    /// </summary>
    internal static string? BundleOf(string program)
    {
        var index = program.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
        return index < 0 ? null : program[..(index + ".app".Length)];
    }

    /// <summary>
    /// The AppleScript for <c>osascript -e</c>: one <c>do shell script</c> with every step joined by <c>&amp;&amp;</c>,
    /// each argument single-quoted. Arguments must have passed <see cref="ProgramPathValidator"/> (or be fixed
    /// options), so they contain no quote, backslash or control character.
    /// </summary>
    internal static string BuildScript(IReadOnlyList<string[]> steps)
    {
        var commands = steps.Select(step => SocketFilter + " " + string.Join(' ', step.Select(Quote)));
        return "do shell script \"" + string.Join(" && ", commands) + "\" with administrator privileges";
    }

    private static string Quote(string argument)
    {
        if (argument.Contains('\'', StringComparison.Ordinal) || argument.Contains('"', StringComparison.Ordinal) ||
            argument.Contains('\\', StringComparison.Ordinal) || argument.Any(char.IsControl))
        {
            throw new ArgumentException("Unsafe argument for the firewall command.", nameof(argument));
        }

        return "'" + argument + "'";
    }

    private bool Change(IReadOnlyList<string[]> steps, out string? failure)
    {
        failure = null;
        if (_isRoot)
        {
            foreach (var step in steps)
            {
                var result = _runner.Run(SocketFilter, step, ChangeTimeout);
                if (!result.Succeeded)
                {
                    failure = result.FailureMessage("socketfilterfw");
                    return false;
                }
            }

            return true;
        }

        var prompt = _runner.Run(OsaScript, ["-e", BuildScript(steps)], ChangeTimeout);
        if (prompt.Succeeded)
        {
            return true;
        }

        // osascript reports a cancelled prompt as error -128 ("User canceled.").
        failure = prompt.Error.Contains("-128", StringComparison.Ordinal)
            ? "The administrator prompt was cancelled; the firewall was not changed."
            : prompt.FailureMessage("osascript");
        return false;
    }

    private string? Read(string option)
    {
        var result = _runner.Run(SocketFilter, [option], ReadTimeout);
        return result.Succeeded ? result.Output : null;
    }
}
