using System.Globalization;
using Helm.Core.SystemInfo;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>One line of <c>systemctl list-units --no-legend --plain</c>: UNIT LOAD ACTIVE SUB DESCRIPTION.</summary>
internal sealed record SystemdUnitLine(string Name, string LoadState, string ActiveState, string SubState,
    string Description);

/// <summary>One line of <c>systemctl list-unit-files --no-legend</c>: UNIT-FILE STATE [VENDOR-PRESET].</summary>
internal sealed record SystemdUnitFileLine(string Name, string State);

/// <summary>
/// Parsers for <c>systemctl</c> text output and the mapping of systemd states to the core enums. Pure functions, so
/// they are tested against captured output on every OS.
/// </summary>
internal static class SystemdOutput
{
    private static readonly char[] Blanks = [' ', '\t'];

    /// <summary>
    /// Parses <c>list-units --no-legend --plain</c>. Columns are separated by runs of blanks and the description is
    /// the rest of the line. Some versions put a status glyph (<c>●</c>, or <c>*</c> in non-UTF-8 locales) before
    /// failed or not-found units even with <c>--plain</c>; unit names never start with either, so it is dropped.
    /// </summary>
    public static List<SystemdUnitLine> ParseListUnits(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var units = new List<SystemdUnitLine>();
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.Length > 0 && line[0] is '●' or '*' or '○')
            {
                line = line[1..].TrimStart();
            }

            if (!TryTakeToken(ref line, out var name) || !TryTakeToken(ref line, out var load) ||
                !TryTakeToken(ref line, out var active) || !TryTakeToken(ref line, out var sub))
            {
                continue;
            }

            units.Add(new SystemdUnitLine(name, load, active, sub, line.Trim().ToString()));
        }

        return units;
    }

    /// <summary>Parses <c>list-unit-files --no-legend</c> (the vendor-preset column of systemd 245+ is ignored).</summary>
    public static List<SystemdUnitFileLine> ParseListUnitFiles(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var files = new List<SystemdUnitFileLine>();
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (TryTakeToken(ref line, out var name) && TryTakeToken(ref line, out var state))
            {
                files.Add(new SystemdUnitFileLine(name, state));
            }
        }

        return files;
    }

    /// <summary>
    /// Parses <c>systemctl show</c> output for several units: one block of <c>Key=Value</c> lines per unit, blocks
    /// separated by an empty line. Values are split at the first <c>=</c> (they may contain more). A repeated key
    /// (several <c>ExecStart=</c> lines) keeps the first value.
    /// </summary>
    public static List<Dictionary<string, string>> ParseShow(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var blocks = new List<Dictionary<string, string>>();
        Dictionary<string, string>? current = null;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.TrimEnd('\r');
            if (line.IsWhiteSpace())
            {
                current = null;
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            if (current is null)
            {
                current = new Dictionary<string, string>(StringComparer.Ordinal);
                blocks.Add(current);
            }

            _ = current.TryAdd(line[..equals].ToString(), line[(equals + 1)..].ToString());
        }

        return blocks;
    }

    /// <summary>
    /// The command line from an <c>ExecStart=</c> property:
    /// <c>{ path=/usr/sbin/sshd ; argv[]=/usr/sbin/sshd -D $OPTS ; ignore_errors=no ; ... }</c>. Returns the
    /// <c>argv[]</c> text, else the <c>path</c>, else null (no ExecStart, e.g. a unit that only has ExecStop).
    /// </summary>
    public static string? ParseExecStart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var argv = Field(value, "argv[]=", " ; ignore_errors=");
        if (!string.IsNullOrWhiteSpace(argv))
        {
            return argv;
        }

        var path = Field(value, "path=", null);
        return string.IsNullOrWhiteSpace(path) ? null : path;

        static string? Field(string value, string key, string? preferredEnd)
        {
            var start = value.IndexOf(key, StringComparison.Ordinal);
            if (start < 0)
            {
                return null;
            }

            start += key.Length;

            // argv may itself contain " ; " (sh -c "a ; b"): there, end at the field that follows argv[].
            var end = preferredEnd is null ? -1 : value.IndexOf(preferredEnd, start, StringComparison.Ordinal);
            if (end < 0)
            {
                end = value.IndexOf(" ;", start, StringComparison.Ordinal);
            }

            if (end < 0)
            {
                end = value.IndexOf(" }", start, StringComparison.Ordinal);
            }

            return (end < 0 ? value[start..] : value[start..end]).Trim();
        }
    }

    /// <summary>
    /// Maps <c>ActiveState</c> (src/basic/unit-def.c <c>unit_active_state_table</c>). <c>active</c> is Running even
    /// with sub-state <c>exited</c> (a oneshot unit with RemainAfterExit has no process, which the null pid shows).
    /// </summary>
    public static ServiceState ToState(string? activeState) => activeState switch
    {
        "active" or "reloading" or "refreshing" => ServiceState.Running,
        "inactive" => ServiceState.Stopped,
        "failed" => ServiceState.Failed,
        "activating" => ServiceState.Starting,
        "deactivating" => ServiceState.Stopping,
        _ => ServiceState.Unknown, // "maintenance" and anything newer
    };

    /// <summary>
    /// Maps <c>UnitFileState</c> (src/shared/install.c <c>unit_file_state_table</c>): enabled starts at boot; static,
    /// indirect, generated, transient, linked and alias start only when something asks; disabled and masked never.
    /// </summary>
    public static ServiceStartMode ToStartMode(string? unitFileState) => unitFileState switch
    {
        "enabled" or "enabled-runtime" => ServiceStartMode.Automatic,
        "static" or "indirect" or "generated" or "transient" or "linked" or "linked-runtime" or "alias" =>
            ServiceStartMode.Manual,
        "disabled" or "masked" or "masked-runtime" => ServiceStartMode.Disabled,
        _ => ServiceStartMode.Unknown, // "bad", empty, anything newer
    };

    /// <summary><c>MainPID</c>: a positive decimal, else null (0 when nothing runs).</summary>
    public static int? ParsePid(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;

    private static bool TryTakeToken(ref ReadOnlySpan<char> line, out string token)
    {
        line = line.TrimStart(Blanks);
        if (line.IsEmpty)
        {
            token = string.Empty;
            return false;
        }

        var end = line.IndexOfAny(Blanks);
        token = (end < 0 ? line : line[..end]).ToString();
        line = end < 0 ? [] : line[end..];
        return true;
    }
}
