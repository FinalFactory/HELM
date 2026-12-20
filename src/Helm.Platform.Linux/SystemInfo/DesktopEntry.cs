using System.Text;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// The keys of an XDG autostart <c>.desktop</c> file that decide what starts (Desktop Entry Specification 1.5, XDG
/// Autostart Specification 0.5). Only the <c>[Desktop Entry]</c> group is read; localized keys (<c>Name[de]</c>) are
/// ignored. Null means the key is absent, so an overriding user file can inherit it.
/// </summary>
/// <param name="Name">Unlocalized <c>Name</c>.</param>
/// <param name="Exec">The <c>Exec</c> command line as written (field codes such as <c>%U</c> included).</param>
/// <param name="Hidden"><c>Hidden</c>.</param>
/// <param name="GnomeAutostartEnabled"><c>X-GNOME-Autostart-enabled</c>.</param>
internal sealed record DesktopEntry(string? Name, string? Exec, bool? Hidden, bool? GnomeAutostartEnabled)
{
    /// <summary>
    /// False when the entry is switched off: <c>Hidden=true</c> (the spec's way to delete an entry for one user) or
    /// <c>X-GNOME-Autostart-enabled=false</c> (what desktop settings write). <c>OnlyShowIn</c>/<c>NotShowIn</c> are
    /// ignored on purpose: they depend on the desktop the user logs into, not on the entry.
    /// </summary>
    public bool Enabled => Hidden != true && GnomeAutostartEnabled != false;

    public static DesktopEntry Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string? name = null;
        string? exec = null;
        bool? hidden = null;
        bool? gnomeEnabled = null;
        var inEntry = false;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                inEntry = line.SequenceEqual("[Desktop Entry]");
                continue;
            }

            var equals = line.IndexOf('=');
            if (!inEntry || equals <= 0)
            {
                continue;
            }

            var key = line[..equals].TrimEnd();
            var value = line[(equals + 1)..].TrimStart();
            switch (key)
            {
                case "Name":
                    name ??= Unescape(value);
                    break;
                case "Exec":
                    exec ??= Unescape(value);
                    break;
                case "Hidden":
                    hidden ??= ParseBool(value);
                    break;
                case "X-GNOME-Autostart-enabled":
                    gnomeEnabled ??= ParseBool(value);
                    break;
            }
        }

        return new DesktopEntry(name, exec, hidden, gnomeEnabled);
    }

    /// <summary>
    /// <c>true</c>/<c>false</c> (the spec; case-insensitive because some tools write <c>True</c>); old files also
    /// use 1/0. Anything else counts as absent.
    /// </summary>
    private static bool? ParseBool(ReadOnlySpan<char> value)
    {
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.SequenceEqual("1"))
        {
            return true;
        }

        if (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value.SequenceEqual("0"))
        {
            return false;
        }

        return null;
    }

    /// <summary>String escapes of the spec: <c>\s \n \t \r \\</c>; any other backslash pair is kept as written.</summary>
    private static string Unescape(ReadOnlySpan<char> value)
    {
        if (value.IndexOf('\\') < 0)
        {
            return value.ToString();
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 == value.Length)
            {
                builder.Append(value[i]);
                continue;
            }

            var next = value[++i];
            _ = next switch
            {
                's' => builder.Append(' '),
                'n' => builder.Append('\n'),
                't' => builder.Append('\t'),
                'r' => builder.Append('\r'),
                '\\' => builder.Append('\\'),
                _ => builder.Append('\\').Append(next),
            };
        }

        return builder.ToString();
    }
}
