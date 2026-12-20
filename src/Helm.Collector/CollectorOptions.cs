using Helm.Ipc;
using Helm.Ipc.CollectorService;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.Collector;

/// <summary>Command line of <c>helm-collector</c> (docs/collector.md).</summary>
internal sealed record CollectorOptions
{
    public const string Usage = """
        helm-collector: HELM's background collector (samples sensors, keeps history, serves the UI).

        Usage: helm-collector [options]
          --run-mode <mode>   with-ui | with-session | always-on (default: a user collector in the foreground)
          --socket <path>     socket to listen on (default: per user; always-on: the system socket)
          --foreground        also log to the console
          --parent-pid <pid>  exit when that process exits (the app starts a "with UI" collector this way)
          --settings <file>   settings file (default: the user's, or the system one for always-on)
          --history <file>    history file (default: the user's, or the system one for always-on)
          --log <file>        log file (default: collector.log in the state directory)
          --accept-changes    let clients change settings and act on processes (system service; off by default)
          --service           run under the Windows service manager (set by the service registration)
          --install-service   install and start the machine-wide system service (requires admin/root)
          --update-service    update the installed system service binary, keeping its configuration
          --uninstall-service stop and remove the system service (keeps history and settings)
          --start-service     start the installed system service
          --stop-service      stop the installed system service
          --source <file>     collector executable to copy for --install-service / --update-service
          --help              show this text
        """;

    /// <summary>The arguments as given, so a restart can start the same collector again.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Unset means a user collector started by hand.</summary>
    public RunMode? RunMode { get; init; }

    public bool Foreground { get; init; }

    public bool Service { get; init; }

    public bool AcceptChanges { get; init; }

    public bool Help { get; init; }

    public int? ParentProcessId { get; init; }

    public string? SocketPath { get; init; }

    public string? SettingsPath { get; init; }

    public string? HistoryPath { get; init; }

    public string? LogPath { get; init; }

    /// <summary>One-shot administrative service action, or null for normal collector operation.</summary>
    public CollectorServiceAction? ServiceAction { get; init; }

    /// <summary>Source executable for <c>--install-service</c> / <c>--update-service</c>.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Linux user to add to the <c>helm</c> group during <c>--install-service</c>.</summary>
    public string? ServiceUser { get; init; }

    /// <summary>Optional file receiving <c>OK</c> / <c>ERR</c> and a status line for elevated UI calls.</summary>
    public string? ResultFile { get; init; }

    /// <summary>The system service: machine-wide socket, settings and history.</summary>
    public bool SystemWide => RunMode == Runtime.Settings.RunMode.AlwaysOn;

    /// <summary>How the collector shows up in the UI's status bar.</summary>
    public string Role => Service || SystemWide ? "service" : RunMode switch
    {
        Runtime.Settings.RunMode.WithSession => "session",
        Runtime.Settings.RunMode.WithUi => "child",
        _ => "foreground",
    };

    public string EffectiveSocketPath => SocketPath ?? (SystemWide ? CollectorPaths.SystemSocket : CollectorPaths.UserSocket);

    public string StateDirectory => SystemWide ? CollectorPaths.SystemStateDirectory : HelmPaths.StateDirectory;

    public string EffectiveLogPath => LogPath ?? Path.Combine(StateDirectory, CollectorPaths.LogFileName);

    public string? EffectiveSettingsPath => SettingsPath ?? (SystemWide ? CollectorPaths.SystemSettingsFile : null);

    public string? EffectiveHistoryPath =>
        HistoryPath ?? (SystemWide ? Path.Combine(CollectorPaths.SystemStateDirectory, HelmPaths.HistoryFileName) : null);

    /// <summary>Parses the arguments; <paramref name="error"/> is set for anything it does not understand.</summary>
    public static CollectorOptions Parse(IReadOnlyList<string> args, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        var options = new CollectorOptions { Arguments = [.. args] };
        error = null;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? Value()
            {
                if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return args[++i];
                }

                return null;
            }

            switch (arg)
            {
                case "--foreground":
                    options = options with { Foreground = true };
                    break;
                case "--service":
                    options = options with { Service = true };
                    break;
                case "--accept-changes":
                    options = options with { AcceptChanges = true };
                    break;
                case "--help" or "-h" or "/?":
                    options = options with { Help = true };
                    break;
                case "--install-service":
                    if (options.ServiceAction is not null) { error = "Only one service action may be given at a time."; return options; }
                    options = options with { ServiceAction = CollectorServiceAction.Install };
                    break;
                case "--update-service":
                    if (options.ServiceAction is not null) { error = "Only one service action may be given at a time."; return options; }
                    options = options with { ServiceAction = CollectorServiceAction.Update };
                    break;
                case "--uninstall-service":
                    if (options.ServiceAction is not null) { error = "Only one service action may be given at a time."; return options; }
                    options = options with { ServiceAction = CollectorServiceAction.Uninstall };
                    break;
                case "--start-service":
                    if (options.ServiceAction is not null) { error = "Only one service action may be given at a time."; return options; }
                    options = options with { ServiceAction = CollectorServiceAction.Start };
                    break;
                case "--stop-service":
                    if (options.ServiceAction is not null) { error = "Only one service action may be given at a time."; return options; }
                    options = options with { ServiceAction = CollectorServiceAction.Stop };
                    break;
                case "--source" or "--result-file":
                    var filePath = Value();
                    if (string.IsNullOrWhiteSpace(filePath))
                    {
                        error = $"{arg} needs a path.";
                        return options;
                    }

                    filePath = Path.GetFullPath(filePath);
                    options = arg == "--source"
                        ? options with { SourcePath = filePath }
                        : options with { ResultFile = filePath };
                    break;
                case "--service-user":
                    var user = Value();
                    if (string.IsNullOrWhiteSpace(user))
                    {
                        error = "--service-user needs a user name.";
                        return options;
                    }

                    options = options with { ServiceUser = user };
                    break;
                case "--run-mode":
                    var mode = Value();
                    if (!CollectorLaunch.TryParseRunMode(mode, out var runMode))
                    {
                        error = $"--run-mode needs with-ui, with-session or always-on, not '{mode}'.";
                        return options;
                    }

                    options = options with { RunMode = runMode };
                    break;
                case "--parent-pid":
                    if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                    {
                        error = "--parent-pid needs a process id.";
                        return options;
                    }

                    options = options with { ParentProcessId = pid };
                    break;
                case "--socket" or "--settings" or "--history" or "--log":
                    var path = Value();
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        error = $"{arg} needs a path.";
                        return options;
                    }

                    path = Path.GetFullPath(path);
                    options = arg switch
                    {
                        "--socket" => options with { SocketPath = path },
                        "--settings" => options with { SettingsPath = path },
                        "--log" => options with { LogPath = path },
                        _ => options with { HistoryPath = path },
                    };
                    break;
                default:
                    error = $"Unknown argument '{arg}'.";
                    return options;
            }
        }

        if (!CollectorPaths.IsValidSocketPath(options.EffectiveSocketPath, out var problem))
        {
            error = problem;
        }

        return options;
    }
}
