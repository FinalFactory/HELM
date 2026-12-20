using Helm.Core.SystemInfo;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Programs started at login: XDG autostart entries (<c>~/.config/autostart</c> for the user,
/// <c>/etc/xdg/autostart</c> for every user; a user file with the same file name replaces the machine one, which is
/// how desktops switch a machine entry off for one user) and, when a systemd user manager answers, the enabled
/// systemd user units. Other <c>$XDG_CONFIG_DIRS</c> entries than <c>/etc/xdg</c> are not read.
/// </summary>
/// <remarks>
/// Keys missing in an overriding user file (often just <c>Hidden=true</c>) are shown from the machine file; whether
/// it is enabled comes from the user file alone. A user unit counts as the user's own when its enablement symlink is
/// under <c>~/.config/systemd/user</c>, otherwise as machine-wide (<c>systemctl --global enable</c>). Enabled template
/// units (<c>foo@.service</c>) are not listed. A failing <c>systemctl --user</c> (no user manager, e.g. a root
/// collector) leaves the units out without an error.
/// </remarks>
internal sealed class LinuxStartupItems(LinuxSystemInfoOptions options, Systemctl? userSystemctl) : IStartupItems
{
    /// <summary>Desktop files larger than this are not autostart entries; skip instead of reading them.</summary>
    private const long MaxDesktopFileBytes = 256 * 1024;

    internal const string UserUnitsLocation = "~/.config/systemd/user";
    internal const string GlobalUnitsLocation = "/etc/systemd/user";

    public IReadOnlyList<StartupItem> GetStartupItems()
    {
        var items = new List<StartupItem>();
        var machine = ReadDesktopFiles(options.MachineAutostartDirectory);
        var user = options.UserAutostartDirectory is { } userDirectory
            ? ReadDesktopFiles(userDirectory)
            : new Dictionary<string, DesktopEntry>(StringComparer.Ordinal);
        foreach (var (file, entry) in user)
        {
            machine.TryGetValue(file, out var overridden);
            items.Add(Create(file, entry, overridden, options.UserAutostartLocation, StartupScope.User));
        }

        foreach (var (file, entry) in machine)
        {
            if (!user.ContainsKey(file))
            {
                items.Add(Create(file, entry, null, LinuxSystemInfoOptions.MachineAutostartLocation,
                    StartupScope.Machine));
            }
        }

        if (userSystemctl is not null)
        {
            AddUserUnits(items, userSystemctl);
        }

        items.Sort(static (a, b) =>
        {
            var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.Location, b.Location, StringComparison.Ordinal);
        });
        return items;
    }

    internal static StartupItem Create(string fileName, DesktopEntry entry, DesktopEntry? overridden,
        string location, StartupScope scope)
    {
        var name = entry.Name ?? overridden?.Name ?? Path.GetFileNameWithoutExtension(fileName);
        var command = entry.Exec ?? overridden?.Exec ?? string.Empty;
        return new StartupItem(name, command, location, scope, entry.Enabled);
    }

    /// <summary>The <c>*.desktop</c> files of one directory by file name; missing or unreadable ones are skipped.</summary>
    internal static Dictionary<string, DesktopEntry> ReadDesktopFiles(string directory)
    {
        var entries = new Dictionary<string, DesktopEntry>(StringComparer.Ordinal);
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.desktop");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return entries;
        }

        try
        {
            foreach (var path in files)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length > MaxDesktopFileBytes)
                    {
                        continue;
                    }

                    entries[info.Name] = DesktopEntry.Parse(File.ReadAllText(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A dangling symlink or a file without read permission is not an autostart entry we can show.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The directory went away while it was being listed: keep what was read.
        }

        return entries;
    }

    private void AddUserUnits(List<StartupItem> items, Systemctl systemctl)
    {
        var listed = systemctl.Run(Systemctl.ListTimeout, ["--state=enabled", "--no-legend", "--no-pager"],
            "list-unit-files");
        if (!listed.Succeeded)
        {
            return;
        }

        var names = new List<string>();
        foreach (var file in SystemdOutput.ParseListUnitFiles(listed.Output))
        {
            if (file.State == "enabled" && !SystemdUnitName.IsTemplate(file.Name))
            {
                names.Add(file.Name);
            }
        }

        if (names.Count == 0)
        {
            return;
        }

        var shown = systemctl.Show(names, "Id,ExecStart");
        var ownUnits = UserEnabledUnitNames();
        foreach (var name in names)
        {
            var command = shown.TryGetValue(name, out var properties) &&
                properties.TryGetValue("ExecStart", out var execStart)
                    ? SystemdOutput.ParseExecStart(execStart)
                    : null;
            var own = ownUnits.Contains(name);
            items.Add(new StartupItem(name, command ?? name, own ? UserUnitsLocation : GlobalUnitsLocation,
                own ? StartupScope.User : StartupScope.Machine, Enabled: true));
        }
    }

    /// <summary>Unit names linked from <c>~/.config/systemd/user/*.wants</c> (and requires/upholds).</summary>
    private HashSet<string> UserEnabledUnitNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var configHome = options.ConfigHome ??
            (options.HomeDirectory is { } home ? Path.Combine(home, ".config") : null);
        if (configHome is null)
        {
            return names;
        }

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(Path.Combine(configHome, "systemd", "user")))
            {
                if (directory.EndsWith(".wants", StringComparison.Ordinal) ||
                    directory.EndsWith(".requires", StringComparison.Ordinal) ||
                    directory.EndsWith(".upholds", StringComparison.Ordinal))
                {
                    foreach (var link in Directory.EnumerateFileSystemEntries(directory))
                    {
                        names.Add(Path.GetFileName(link));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No user unit directory: every enabled unit is enabled globally.
        }

        return names;
    }
}
