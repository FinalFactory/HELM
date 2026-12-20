using Helm.Core.SystemInfo;

namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Lists systemd service units with three <c>systemctl</c> runs: <c>list-units --all</c> (loaded units, including
/// instances such as <c>getty@tty1.service</c>), <c>list-unit-files</c> (installed units that are not loaded, e.g.
/// disabled ones) and one batched <c>show</c> for all of them (pid, description, user, command line, states).
/// On demand only (a page is open): each call spawns systemctl and takes some 10–300 ms.
/// </summary>
/// <remarks>
/// Left out: template unit files (<c>foo@.service</c>, not startable themselves), aliases (listed under their real
/// name) and units systemd only knows by reference (<c>not-found</c> and inactive). The display name is the unit's
/// <c>Description=</c>, which is a short title in systemd; there is no longer description. Units without
/// <c>User=</c> run as root, which is what the account says; <c>DynamicUser=yes</c> units have no fixed account
/// (null). If <c>show</c> fails, states and description come from the list output and the rest is null.
/// </remarks>
internal sealed class SystemdServiceList(Systemctl systemctl) : IServiceList
{
    internal const string ShowProperties =
        "Id,Description,LoadState,MainPID,ActiveState,SubState,UnitFileState,User,DynamicUser,ExecStart";

    /// <exception cref="IOException">systemctl could not list the units at all (its message is included).</exception>
    public IReadOnlyList<ServiceInfo> GetServices()
    {
        var listed = systemctl.Run(Systemctl.ListTimeout,
            ["--type=service", "--all", "--no-legend", "--plain", "--no-pager"], "list-units");
        if (!listed.Succeeded)
        {
            throw new IOException("systemctl list-units failed: " + listed.FailureMessage("systemctl"));
        }

        var units = new Dictionary<string, SystemdUnitLine>(StringComparer.Ordinal);
        foreach (var unit in SystemdOutput.ParseListUnits(listed.Output))
        {
            if (unit.Name.EndsWith(SystemdUnitName.ServiceSuffix, StringComparison.Ordinal))
            {
                units.TryAdd(unit.Name, unit);
            }
        }

        // Unit files add installed services that are not loaded; a failure here only loses those.
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var listedFiles = systemctl.Run(Systemctl.ListTimeout, ["--type=service", "--no-legend", "--no-pager"],
            "list-unit-files");
        if (listedFiles.Succeeded)
        {
            foreach (var file in SystemdOutput.ParseListUnitFiles(listedFiles.Output))
            {
                if (file.Name.EndsWith(SystemdUnitName.ServiceSuffix, StringComparison.Ordinal) &&
                    !SystemdUnitName.IsTemplate(file.Name) && file.State != "alias")
                {
                    files.TryAdd(file.Name, file.State);
                }
            }
        }

        var names = new List<string>(units.Keys);
        foreach (var name in files.Keys)
        {
            if (!units.ContainsKey(name))
            {
                names.Add(name);
            }
        }

        names.Sort(StringComparer.Ordinal);
        var shown = systemctl.Show(names, ShowProperties);
        var services = new List<ServiceInfo>(names.Count);
        foreach (var name in names)
        {
            units.TryGetValue(name, out var unit);
            files.TryGetValue(name, out var fileState);
            shown.TryGetValue(name, out var properties);
            if (Create(name, unit, fileState, properties) is { } service)
            {
                services.Add(service);
            }
        }

        return services;
    }

    /// <summary>Combines what the three commands said about one unit; null when it is not a real service.</summary>
    internal static ServiceInfo? Create(string name, SystemdUnitLine? unit, string? fileState,
        Dictionary<string, string>? properties)
    {
        var load = Value(properties, "LoadState") ?? unit?.LoadState;
        var active = Value(properties, "ActiveState") ?? unit?.ActiveState;
        if (load == "not-found" && active is null or "inactive")
        {
            return null;
        }

        var description = Value(properties, "Description") ?? NullIfEmpty(unit?.Description);
        var unitFileState = Value(properties, "UnitFileState") ?? fileState;
        var state = SystemdOutput.ToState(active ?? (unit is null && fileState is not null ? "inactive" : null));
        var pid = state is ServiceState.Running or ServiceState.Starting or ServiceState.Stopping
            ? SystemdOutput.ParsePid(Value(properties, "MainPID"))
            : null;
        string? account = null;
        if (properties is not null)
        {
            account = Value(properties, "User") ??
                (Value(properties, "DynamicUser") == "yes" ? null : "root");
        }

        return new ServiceInfo(name, description ?? name, null, state, SystemdOutput.ToStartMode(unitFileState),
            pid, account, SystemdOutput.ParseExecStart(Value(properties, "ExecStart")));
    }

    private static string? Value(Dictionary<string, string>? properties, string key) =>
        properties is not null && properties.TryGetValue(key, out var value) ? NullIfEmpty(value) : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
