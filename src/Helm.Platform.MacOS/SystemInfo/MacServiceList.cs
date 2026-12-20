using System.Globalization;
using Helm.Core.SystemInfo;

namespace Helm.Platform.MacOS.SystemInfo;

/// <summary>Where the macOS system lists look; tests point the folders at a temporary tree.</summary>
internal sealed class MacSystemInfoOptions
{
    /// <summary>Prefix for the absolute launchd folders (empty on the live machine).</summary>
    public string Root { get; init; } = string.Empty;

    /// <summary>The current user's home, or null when unknown.</summary>
    public string? HomeDirectory { get; init; }

    public ICommandRunner Commands { get; init; } = ProcessCommandRunner.Instance;

    public string LaunchctlPath { get; init; } = "/bin/launchctl";

    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The folder on disk, or null for the user folder without a home directory.</summary>
    public string? DirectoryOf(LaunchdFolder folder) => folder switch
    {
        LaunchdFolder.SystemDaemons => Root + "/System/Library/LaunchDaemons",
        LaunchdFolder.Daemons => Root + "/Library/LaunchDaemons",
        LaunchdFolder.Agents => Root + "/Library/LaunchAgents",
        LaunchdFolder.UserAgents => HomeDirectory is null ? null : Path.Combine(HomeDirectory, "Library", "LaunchAgents"),
        _ => null,
    };

    /// <summary>How a folder is shown.</summary>
    public static string LocationOf(LaunchdFolder folder) => folder switch
    {
        LaunchdFolder.SystemDaemons => "/System/Library/LaunchDaemons",
        LaunchdFolder.Daemons => "/Library/LaunchDaemons",
        LaunchdFolder.Agents => "/Library/LaunchAgents",
        _ => "~/Library/LaunchAgents",
    };

    public static MacSystemInfoOptions ForLiveMachine()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return new MacSystemInfoOptions { HomeDirectory = string.IsNullOrEmpty(home) ? null : home };
    }
}

/// <summary>One line of <c>launchctl list</c>: PID (or <c>-</c>), last exit status, label; tab-separated.</summary>
internal sealed record LaunchctlEntry(string Label, int? ProcessId, int? LastExitStatus);

/// <summary>
/// launchd jobs: <c>launchctl list</c> (the caller's domain: the user's GUI session for a user, the system domain for
/// root) for pid and last exit status, joined by label with the plists of the four launchd folders for start mode,
/// account and command. Plist jobs that are not in the caller's domain (system daemons, seen from a user) have an
/// unknown state. On demand only: spawns launchctl and reads a few hundred small files.
/// </summary>
/// <remarks>Compiles; untested on macOS (no Mac available).</remarks>
internal sealed class MacServiceList(MacSystemInfoOptions options) : IServiceList
{
    private static readonly LaunchdFolder[] Folders =
        [LaunchdFolder.SystemDaemons, LaunchdFolder.Daemons, LaunchdFolder.Agents, LaunchdFolder.UserAgents];

    /// <exception cref="IOException">launchctl could not list the jobs (its message is included).</exception>
    public IReadOnlyList<ServiceInfo> GetServices()
    {
        var listed = options.Commands.Run(options.LaunchctlPath, ["list"], MacSystemInfoOptions.CommandTimeout);
        if (!listed.Succeeded)
        {
            throw new IOException("launchctl list failed: " + listed.FailureMessage("launchctl"));
        }

        var entries = ParseList(listed.Output);
        var jobs = new Dictionary<string, LaunchdJob>(StringComparer.Ordinal);
        foreach (var folder in Folders)
        {
            if (options.DirectoryOf(folder) is { } directory)
            {
                foreach (var job in LaunchdJobs.ReadFolder(directory, folder).Jobs)
                {
                    jobs.TryAdd(job.Label, job); // the first folder wins, like launchd's system-before-user order
                }
            }
        }

        var services = new List<ServiceInfo>(entries.Count + jobs.Count);
        foreach (var entry in entries.Values)
        {
            jobs.TryGetValue(entry.Label, out var job);
            services.Add(Create(entry, job));
        }

        foreach (var job in jobs.Values)
        {
            if (!entries.ContainsKey(job.Label))
            {
                services.Add(Create(null, job));
            }
        }

        services.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return services;
    }

    /// <summary>
    /// Running with a pid; without one, a positive last exit status is Failed and zero or a signal (negative,
    /// e.g. -9 or -15 when launchd ends an idle on-demand job) is Stopped. Not listed at all: Unknown.
    /// </summary>
    internal static ServiceInfo Create(LaunchctlEntry? entry, LaunchdJob? job)
    {
        var label = entry?.Label ?? job!.Label;
        var state = entry switch
        {
            null => ServiceState.Unknown,
            { ProcessId: not null } => ServiceState.Running,
            { LastExitStatus: > 0 } => ServiceState.Failed,
            _ => ServiceState.Stopped,
        };
        return new ServiceInfo(label, label, null, state, job?.StartMode ?? ServiceStartMode.Unknown,
            entry?.ProcessId, job?.Account, job?.Command);
    }

    /// <summary>Parses <c>launchctl list</c>; the header line and malformed lines are skipped.</summary>
    internal static Dictionary<string, LaunchctlEntry> ParseList(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var entries = new Dictionary<string, LaunchctlEntry>(StringComparer.Ordinal);
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.TrimEnd('\r');
            var firstTab = line.IndexOf('\t');
            if (firstTab <= 0)
            {
                continue;
            }

            var rest = line[(firstTab + 1)..];
            var secondTab = rest.IndexOf('\t');
            if (secondTab <= 0)
            {
                continue;
            }

            var pidText = line[..firstTab].Trim();
            var statusText = rest[..secondTab].Trim();
            var label = rest[(secondTab + 1)..].Trim();
            if (label.IsEmpty || pidText.SequenceEqual("PID"))
            {
                continue;
            }

            int? pid = int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0
                ? p
                : null;
            int? status = int.TryParse(statusText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                out var s) ? s : null;
            var name = label.ToString();
            entries.TryAdd(name, new LaunchctlEntry(name, pid, status));
        }

        return entries;
    }
}

/// <summary>
/// Login programs from LaunchAgents that start at load: <c>~/Library/LaunchAgents</c> (user) and
/// <c>/Library/LaunchAgents</c> (every user). Login Items from System Settings have no public API and are not listed.
/// </summary>
/// <remarks>Compiles; untested on macOS (no Mac available).</remarks>
internal sealed class MacStartupItems(MacSystemInfoOptions options) : IStartupItems
{
    public IReadOnlyList<StartupItem> GetStartupItems()
    {
        var items = new List<StartupItem>();
        Add(items, LaunchdFolder.UserAgents, StartupScope.User);
        Add(items, LaunchdFolder.Agents, StartupScope.Machine);
        items.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return items;
    }

    private void Add(List<StartupItem> items, LaunchdFolder folder, StartupScope scope)
    {
        if (options.DirectoryOf(folder) is not { } directory)
        {
            return;
        }

        foreach (var job in LaunchdJobs.ReadFolder(directory, folder).Jobs)
        {
            if (job.StartsAtLoad)
            {
                items.Add(new StartupItem(job.Label, job.Command ?? string.Empty,
                    MacSystemInfoOptions.LocationOf(folder), scope, Enabled: job.Disabled != true));
            }
        }
    }
}
