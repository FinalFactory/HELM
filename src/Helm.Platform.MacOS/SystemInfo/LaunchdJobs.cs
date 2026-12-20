using Helm.Core.SystemInfo;

namespace Helm.Platform.MacOS.SystemInfo;

/// <summary>The launchd folders HELM reads, in launchd's precedence order (system first).</summary>
internal enum LaunchdFolder : byte
{
    /// <summary><c>/System/Library/LaunchDaemons</c>: Apple's daemons, run as root at boot.</summary>
    SystemDaemons,

    /// <summary><c>/Library/LaunchDaemons</c>: third-party daemons.</summary>
    Daemons,

    /// <summary><c>/Library/LaunchAgents</c>: agents loaded for every user at login.</summary>
    Agents,

    /// <summary><c>~/Library/LaunchAgents</c>: the current user's agents.</summary>
    UserAgents,
}

/// <summary>What a launchd job plist says (launchd.plist(5)).</summary>
/// <param name="Label">The <c>Label</c> key, or the file name without <c>.plist</c> when it is missing.</param>
/// <param name="Folder">Where the plist is.</param>
/// <param name="Command"><c>ProgramArguments</c> joined with spaces, else <c>Program</c>, else null.</param>
/// <param name="RunAtLoad"><c>RunAtLoad</c>, or null when absent.</param>
/// <param name="KeepAlive">True for <c>KeepAlive=true</c> or a <c>KeepAlive</c> dictionary with
/// <c>SuccessfulExit</c>: both start the job at load.</param>
/// <param name="Disabled"><c>Disabled</c>, or null when absent.</param>
/// <param name="UserName"><c>UserName</c>, or null.</param>
internal sealed record LaunchdJob(string Label, LaunchdFolder Folder, string? Command, bool? RunAtLoad, bool KeepAlive,
    bool? Disabled, string? UserName)
{
    /// <summary>launchd starts it when the plist is loaded (at boot for daemons, at login for agents).</summary>
    public bool StartsAtLoad => RunAtLoad == true || KeepAlive;

    /// <summary>
    /// Disabled → Disabled; RunAtLoad or KeepAlive → Automatic; otherwise launchd starts it on demand (socket, timer,
    /// path, Mach service) → Manual. The <c>launchctl disable</c> override database is not read (root only).
    /// </summary>
    public ServiceStartMode StartMode =>
        Disabled == true ? ServiceStartMode.Disabled
        : StartsAtLoad ? ServiceStartMode.Automatic
        : ServiceStartMode.Manual;

    /// <summary><c>UserName</c>; daemons without one run as root; agents run as the logged-in user (null).</summary>
    public string? Account =>
        UserName ?? (Folder is LaunchdFolder.SystemDaemons or LaunchdFolder.Daemons ? "root" : null);

    /// <summary>Builds a job from a parsed plist root; null when the root is not a dictionary.</summary>
    public static LaunchdJob? FromPlist(PlistNode root, string fileName, LaunchdFolder folder)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (root.Kind != PlistKind.Dictionary)
        {
            return null;
        }

        var label = root["Label"]?.AsString();
        if (string.IsNullOrWhiteSpace(label))
        {
            label = Path.GetFileNameWithoutExtension(fileName);
        }

        string? command = null;
        if (root["ProgramArguments"] is { Kind: PlistKind.Array, Items: { Count: > 0 } arguments })
        {
            command = string.Join(' ', arguments.Select(a => a.Text ?? string.Empty));
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            command = root["Program"]?.AsString();
        }

        var keepAlive = root["KeepAlive"] switch
        {
            { Kind: PlistKind.Boolean, Boolean: var value } => value,
            { Kind: PlistKind.Dictionary } conditions => conditions["SuccessfulExit"] is not null,
            _ => false,
        };

        return new LaunchdJob(label, folder, string.IsNullOrWhiteSpace(command) ? null : command,
            root["RunAtLoad"]?.AsBoolean(), keepAlive, root["Disabled"]?.AsBoolean(), root["UserName"]?.AsString());
    }
}

/// <summary>Result of reading one launchd folder.</summary>
/// <param name="Jobs">The jobs of the XML plists.</param>
/// <param name="BinaryFiles">Plists skipped because they are binary.</param>
/// <param name="InvalidFiles">Files that are not readable property lists.</param>
internal sealed record LaunchdFolderContents(List<LaunchdJob> Jobs, int BinaryFiles, int InvalidFiles);

/// <summary>Reads the job plists of the launchd folders.</summary>
internal static class LaunchdJobs
{
    public static LaunchdFolderContents ReadFolder(string directory, LaunchdFolder folder)
    {
        var jobs = new List<LaunchdJob>();
        var binary = 0;
        var invalid = 0;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.plist");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new LaunchdFolderContents(jobs, 0, 0);
        }

        try
        {
            foreach (var path in files)
            {
                byte[] bytes;
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length > PropertyList.MaxBytes)
                    {
                        invalid++;
                        continue;
                    }

                    bytes = File.ReadAllBytes(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    invalid++;
                    continue;
                }

                switch (PropertyList.Parse(bytes, out var root))
                {
                    case PlistFormat.Binary:
                        binary++;
                        break;
                    case PlistFormat.Xml when LaunchdJob.FromPlist(root!, Path.GetFileName(path), folder) is { } job:
                        jobs.Add(job);
                        break;
                    default:
                        invalid++;
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder went away while it was listed: keep what was read.
        }

        return new LaunchdFolderContents(jobs, binary, invalid);
    }
}
