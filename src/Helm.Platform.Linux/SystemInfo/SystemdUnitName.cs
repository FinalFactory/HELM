namespace Helm.Platform.Linux.SystemInfo;

/// <summary>Validation of systemd unit names before they are passed to <c>systemctl</c>.</summary>
internal static class SystemdUnitName
{
    /// <summary><c>UNIT_NAME_MAX</c> (systemd src/basic/unit-name.h) is 256 including the terminating NUL.</summary>
    public const int MaxLength = 255;

    public const string ServiceSuffix = ".service";

    /// <summary>
    /// True for a concrete service unit name: only the characters systemd allows in unit names
    /// (<c>[A-Za-z0-9:_.\-@\\]</c>, see <c>VALID_CHARS</c> in src/basic/unit-name.c), a non-empty prefix, at most one
    /// <c>@</c>, ending in <c>.service</c>, and not a template (<c>foo@.service</c> cannot be started). Anything else
    /// (spaces, <c>/</c>, quotes, a leading <c>-</c> that could read as an option, empty) is rejected.
    /// </summary>
    public static bool IsValidServiceName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength ||
            !name.EndsWith(ServiceSuffix, StringComparison.Ordinal) || name.Length == ServiceSuffix.Length ||
            name[0] is '-' or '.' or '@')
        {
            return false;
        }

        var ats = 0;
        foreach (var c in name)
        {
            if (c == '@')
            {
                ats++;
            }
            else if (!IsValidChar(c))
            {
                return false;
            }
        }

        return ats switch
        {
            0 => true,
            1 => name[^(ServiceSuffix.Length + 1)] != '@', // "foo@.service" is a template, not a unit
            _ => false,
        };
    }

    /// <summary>True for <c>foo@.service</c>-style template unit files.</summary>
    public static bool IsTemplate(string name) => name.Contains("@.", StringComparison.Ordinal);

    private static bool IsValidChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or ':' or '_' or '.' or '-' or '\\';
}
