using System.Text;
using Helm.Core.SystemInfo;
using Helm.Platform.MacOS.SystemInfo;

namespace Helm.Platform.MacOS.Tests.SystemInfo;

/// <summary>launchctl list parsing, plist-to-job mapping, the service list and LaunchAgent startup items.</summary>
public sealed class LaunchdTests : IDisposable
{
    private const string LaunchctlList = "PID\tStatus\tLabel\n" +
        "-\t0\tcom.apple.SafariHistoryServiceAgent\n" +
        "327\t0\tcom.apple.Finder\n" +
        "-\t-9\tcom.apple.mdworker.shared.0B000000-0000-0000-0000-000000000000\n" +
        "-\t78\tcom.example.updater\n" +
        "512\t-15\tcom.example.agent\n" +
        "garbage line without tabs\n" +
        "-\t0\t\n" +
        "88\t0\tapplication.com.apple.Terminal.123456.789\r\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "helm-launchd-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public void Launchctl_list_gives_pid_status_and_label()
    {
        var entries = MacServiceList.ParseList(LaunchctlList);

        Assert.Equal(6, entries.Count);
        Assert.Equal(new LaunchctlEntry("com.apple.Finder", 327, 0), entries["com.apple.Finder"]);
        Assert.Equal(new LaunchctlEntry("com.example.updater", null, 78), entries["com.example.updater"]);
        Assert.Equal(-9, entries["com.apple.mdworker.shared.0B000000-0000-0000-0000-000000000000"].LastExitStatus);
        Assert.Equal(88, entries["application.com.apple.Terminal.123456.789"].ProcessId);
        Assert.DoesNotContain("Label", entries.Keys);
    }

    [Fact]
    public void Plist_keys_map_to_start_mode_account_and_command()
    {
        Assert.Equal(PlistFormat.Xml, PropertyList.Parse(Encoding.UTF8.GetBytes(PropertyListTests.AgentPlist), out var root));

        var job = LaunchdJob.FromPlist(root!, "ignored.plist", LaunchdFolder.UserAgents)!;

        Assert.Equal("com.example.updater", job.Label);
        Assert.Equal("/Applications/Example.app/Contents/MacOS/updater --background a & b", job.Command);
        Assert.Equal(ServiceStartMode.Automatic, job.StartMode);
        Assert.Null(job.Account);
        Assert.False(job.Disabled);
    }

    [Theory]
    [InlineData("<key>RunAtLoad</key><true/>", ServiceStartMode.Automatic)]
    [InlineData("<key>KeepAlive</key><true/>", ServiceStartMode.Automatic)]
    [InlineData("<key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>", ServiceStartMode.Automatic)]
    [InlineData("<key>KeepAlive</key><dict><key>NetworkState</key><true/></dict>", ServiceStartMode.Manual)]
    [InlineData("<key>KeepAlive</key><false/>", ServiceStartMode.Manual)]
    [InlineData("<key>MachServices</key><dict/>", ServiceStartMode.Manual)]
    [InlineData("<key>RunAtLoad</key><true/><key>Disabled</key><true/>", ServiceStartMode.Disabled)]
    public void Start_mode_follows_launchd_plist(string keys, ServiceStartMode expected)
    {
        var job = Job($"<plist><dict><key>Label</key><string>x</string>{keys}</dict></plist>", LaunchdFolder.Daemons);

        Assert.Equal(expected, job.StartMode);
    }

    [Fact]
    public void Missing_label_uses_the_file_name_and_daemons_run_as_root_unless_UserName_says_otherwise()
    {
        var daemon = Job("<plist><dict><key>Program</key><string>/usr/libexec/x</string></dict></plist>",
            LaunchdFolder.SystemDaemons, "com.apple.x.plist");
        var named = Job("<plist><dict><key>Label</key><string>y</string><key>UserName</key><string>_www</string></dict></plist>",
            LaunchdFolder.Daemons);

        Assert.Equal("com.apple.x", daemon.Label);
        Assert.Equal("/usr/libexec/x", daemon.Command);
        Assert.Equal("root", daemon.Account);
        Assert.Equal("_www", named.Account);
        Assert.Null(named.Command);
        Assert.Null(LaunchdJob.FromPlist(Root("<plist><array/></plist>"), "a.plist", LaunchdFolder.Agents));
    }

    [Fact]
    public void Service_list_joins_launchctl_and_plists_by_label()
    {
        var options = WriteFolders();

        var services = new MacServiceList(options).GetServices();

        var call = Assert.Single(((ScriptedRunner)options.Commands).Calls);
        Assert.Equal("/bin/launchctl", call.Executable);
        Assert.Equal(["list"], call.Arguments);
        Assert.Equal(services.Select(s => s.Name).Order(StringComparer.Ordinal), services.Select(s => s.Name));
        var updater = Assert.Single(services, s => s.Name == "com.example.updater");
        Assert.Equal(new ServiceInfo("com.example.updater", "com.example.updater", null, ServiceState.Failed,
            ServiceStartMode.Automatic, null, null, "/opt/updater --background"), updater);
        var agent = Assert.Single(services, s => s.Name == "com.example.agent");
        Assert.Equal((ServiceState.Running, 512, ServiceStartMode.Disabled), (agent.State, agent.ProcessId, agent.StartMode));
        var finder = Assert.Single(services, s => s.Name == "com.apple.Finder");
        Assert.Equal((ServiceState.Running, ServiceStartMode.Unknown, (string?)null),
            (finder.State, finder.StartMode, finder.ExecutablePath));
        Assert.Equal(ServiceState.Stopped,
            Assert.Single(services, s => s.Name.StartsWith("com.apple.mdworker", StringComparison.Ordinal)).State);

        // A daemon that the caller's launchd domain does not list: known from its plist only.
        var daemon = Assert.Single(services, s => s.Name == "com.example.daemon");
        Assert.Equal(new ServiceInfo("com.example.daemon", "com.example.daemon", null, ServiceState.Unknown,
            ServiceStartMode.Automatic, null, "root", "/usr/local/bin/exampled"), daemon);

        // The binary plist and the broken file are skipped.
        Assert.DoesNotContain(services, s => s.Name is "com.example.binary" or "broken");
        // 6 listed by launchctl + 4 only in plists (user agent, on-demand agent, daemon, system daemon).
        Assert.Equal(10, services.Count);
        Assert.Equal(ServiceStartMode.Manual, Assert.Single(services, s => s.Name == "com.apple.backupd").StartMode);
    }

    [Fact]
    public void Failing_launchctl_throws_with_its_message()
    {
        var options = new MacSystemInfoOptions
        {
            Root = _root,
            Commands = new ScriptedRunner(new CommandResult(1, string.Empty, "Could not list jobs\n")),
        };

        var error = Assert.Throws<IOException>(() => new MacServiceList(options).GetServices());

        Assert.Equal("launchctl list failed: Could not list jobs", error.Message);
    }

    [Fact]
    public void Startup_items_are_the_launch_agents_that_run_at_load()
    {
        var options = WriteFolders();

        var items = new MacStartupItems(options).GetStartupItems();

        Assert.Equal(
        [
            new StartupItem("com.example.agent", "/opt/agent", "/Library/LaunchAgents", StartupScope.Machine, false),
            new StartupItem("com.example.updater", "/opt/updater --background", "~/Library/LaunchAgents",
                StartupScope.User, true),
        ], items);
    }

    [Fact]
    public void Missing_folders_give_empty_lists()
    {
        var options = new MacSystemInfoOptions { Root = _root, HomeDirectory = null };

        Assert.Empty(new MacStartupItems(options).GetStartupItems());
        var contents = LaunchdJobs.ReadFolder(Path.Combine(_root, "nope"), LaunchdFolder.Agents);
        Assert.Empty(contents.Jobs);
    }

    [Fact]
    public void Folder_reading_counts_binary_and_invalid_files()
    {
        var options = WriteFolders();

        var contents = LaunchdJobs.ReadFolder(options.DirectoryOf(LaunchdFolder.Agents)!, LaunchdFolder.Agents);

        Assert.Equal(["com.example.agent", "com.example.ondemand"], contents.Jobs.Select(j => j.Label).Order());
        Assert.Equal(1, contents.BinaryFiles);
        Assert.Equal(1, contents.InvalidFiles);
    }

    private MacSystemInfoOptions WriteFolders()
    {
        var home = Path.Combine(_root, "Users", "alice");
        Write(Path.Combine(home, "Library", "LaunchAgents", "com.example.updater.plist"),
            Plist("com.example.updater", "<key>ProgramArguments</key><array><string>/opt/updater</string>" +
                "<string>--background</string></array><key>RunAtLoad</key><true/>"));
        Write(Path.Combine(home, "Library", "LaunchAgents", "com.example.useronly.plist"),
            Plist("com.example.useronly", "<key>Program</key><string>/opt/useronly</string>"));
        var agents = _root + "/Library/LaunchAgents";
        Write(Path.Combine(agents, "com.example.agent.plist"), Plist("com.example.agent",
            "<key>Program</key><string>/opt/agent</string><key>KeepAlive</key><true/><key>Disabled</key><true/>"));
        Write(Path.Combine(agents, "com.example.ondemand.plist"), Plist("com.example.ondemand",
            "<key>Program</key><string>/opt/ondemand</string><key>StartInterval</key><integer>60</integer>"));
        File.WriteAllBytes(Path.Combine(agents, "com.example.binary.plist"), "bplist00\u0001"u8.ToArray());
        Write(Path.Combine(agents, "broken.plist"), "<plist><dict><key>Label</key>");
        Write(Path.Combine(agents, "notes.txt"), "not a plist");
        Write(Path.Combine(_root + "/Library/LaunchDaemons", "com.example.daemon.plist"), Plist("com.example.daemon",
            "<key>ProgramArguments</key><array><string>/usr/local/bin/exampled</string></array>" +
            "<key>RunAtLoad</key><true/>"));
        Write(Path.Combine(_root + "/System/Library/LaunchDaemons", "com.apple.backupd.plist"), Plist(
            "com.apple.backupd", "<key>Program</key><string>/System/Library/CoreServices/backupd</string>"));
        return new MacSystemInfoOptions
        {
            Root = _root,
            HomeDirectory = home,
            Commands = new ScriptedRunner(new CommandResult(0, LaunchctlList, string.Empty)),
        };
    }

    private static string Plist(string label, string keys) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
        "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\"><dict><key>Label</key><string>" +
        label + "</string>" + keys + "</dict></plist>\n";

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static PlistNode Root(string xml)
    {
        Assert.Equal(PlistFormat.Xml, PropertyList.Parse(Encoding.UTF8.GetBytes(xml), out var root));
        return root!;
    }

    private static LaunchdJob Job(string xml, LaunchdFolder folder, string fileName = "x.plist") =>
        LaunchdJob.FromPlist(Root(xml), fileName, folder)!;

    /// <summary>Answers every command with one result and records the calls.</summary>
    private sealed class ScriptedRunner(CommandResult result) : ICommandRunner
    {
        public List<(string Executable, string[] Arguments)> Calls { get; } = [];

        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add((executable, [.. arguments]));
            return result;
        }
    }
}
