namespace Helm.Platform.Linux.SystemInfo;

/// <summary>
/// Runs <c>systemctl</c> for the system manager or (with <paramref name="user"/>) the caller's user manager. Options
/// always come before <c>--</c>, so a unit name can never be read as an option.
/// </summary>
internal sealed class Systemctl(ICommandRunner runner, string executable, bool user = false)
{
    /// <summary>Where distributions install systemctl. An absolute path, so a root collector never searches PATH.</summary>
    public static readonly string[] KnownPaths =
        ["/usr/bin/systemctl", "/bin/systemctl", "/run/current-system/sw/bin/systemctl"];

    /// <summary>Listing timeout: a few hundred units take well under a second.</summary>
    public static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Start/stop timeout. systemctl waits until the job finishes (up to the unit's own TimeoutStartSec, 90 s by
    /// default); killing systemctl afterwards does not cancel the job.
    /// </summary>
    public static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Units per <c>systemctl show</c> call, to keep the command line bounded.</summary>
    public const int ShowBatchSize = 256;

    public string Executable { get; } = executable;

    public bool IsUser { get; } = user;

    /// <summary>The first existing <see cref="KnownPaths"/> entry, or null.</summary>
    public static string? Find(Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        return Array.Find(KnownPaths, path => fileExists(path));
    }

    public CommandResult Run(TimeSpan timeout, IReadOnlyList<string> options, string? verb = null,
        IEnumerable<string>? units = null)
    {
        var arguments = new List<string>();
        if (IsUser)
        {
            arguments.Add("--user");
        }

        arguments.AddRange(options);
        if (verb is not null)
        {
            arguments.Add("--");
            arguments.Add(verb);
            if (units is not null)
            {
                arguments.AddRange(units);
            }
        }

        return runner.Run(Executable, arguments, timeout);
    }

    /// <summary>Runs <c>show</c> for <paramref name="units"/> in batches and merges the blocks.</summary>
    /// <returns>Property blocks by unit <c>Id</c>; units of a failed batch are missing.</returns>
    public Dictionary<string, Dictionary<string, string>> Show(IReadOnlyList<string> units, string properties)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        for (var offset = 0; offset < units.Count; offset += ShowBatchSize)
        {
            var batch = units.Skip(offset).Take(ShowBatchSize);
            var shown = Run(ListTimeout, ["--no-pager", "--property=" + properties], "show", batch);
            if (!shown.Succeeded)
            {
                continue;
            }

            foreach (var block in SystemdOutput.ParseShow(shown.Output))
            {
                if (block.TryGetValue("Id", out var id) && id.Length > 0)
                {
                    result.TryAdd(id, block);
                }
            }
        }

        return result;
    }
}
