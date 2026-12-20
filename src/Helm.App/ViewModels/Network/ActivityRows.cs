using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.Core.Network;
using Helm.Core.Sensors;

namespace Helm.App.ViewModels.Network;

/// <summary>
/// One application in the Apps view: live rates (from the process list where per-process traffic is measured), bytes
/// and remote endpoints over the range, a traffic sparkline, and chips for listening sockets and a HELM block rule.
/// Rows are updated in place across scans, so the selection and the list position stay put.
/// </summary>
public sealed partial class ActivityAppRowViewModel : ObservableObject
{
    internal ActivityAppRowViewModel(string appKey, string name, TrafficSeries history)
    {
        AppKey = appKey;
        Name = name;
        History = history;
        ReceiveSensor = TrafficSeries.SensorFor(appKey, TrafficDirection.Receive);
        SendSensor = TrafficSeries.SensorFor(appKey, TrafficDirection.Send);
    }

    /// <summary>Application group (<c>ProcessInfo.GroupKey</c>), "system" or "pid/…" for sockets without a known process.</summary>
    public string AppKey { get; }

    public string Name { get; }

    /// <summary>The page's traffic series, for the row's sparkline.</summary>
    public TrafficSeries History { get; }

    public SensorId ReceiveSensor { get; }

    public SensorId SendSensor { get; }

    /// <summary>The executable to block, or null when it is not known (the application is not running).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBlock), nameof(ProgramText), nameof(PathToolTip))]
    public partial string? Program { get; internal set; }

    public bool CanBlock => Program is not null;

    public string ProgramText => Program ?? SensorFormatter.NotAvailable;

    /// <summary>
    /// The executable's path for the name's tooltip: the program, or the application key when that is a path (an
    /// application that is not running now); null for "System" and unknown pids.
    /// </summary>
    public string? PathToolTip => Program ?? (Path.IsPathFullyQualified(AppKey) ? AppKey : null);

    /// <summary>
    /// Where the executable lives, shown after the name when another row has the same name ("bin",
    /// "WindowsApps\Claude_…"); null when the name is unique (<see cref="AppLocations"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocation))]
    public partial string? Location { get; internal set; }

    public bool HasLocation => Location is not null;

    /// <summary>Receive rate now in bytes per second; NaN when per-process traffic is not measured.</summary>
    public double ReceiveRate { get; private set; } = double.NaN;

    public double SendRate { get; private set; } = double.NaN;

    /// <summary>Bytes received in the range; NaN when not measured.</summary>
    public double ReceivedBytes { get; private set; } = double.NaN;

    public double SentBytes { get; private set; } = double.NaN;

    public int Remotes { get; private set; }

    /// <summary>Sockets open now.</summary>
    public int OpenSockets { get; private set; }

    [ObservableProperty]
    public partial string ReceiveText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string SendText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>"↓ 1.2 GiB  ↑ 40.0 MiB" over the range, or a dash.</summary>
    [ObservableProperty]
    public partial string RangeText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string RemotesText { get; private set; } = "0";

    /// <summary>Has a listening socket (a server).</summary>
    [ObservableProperty]
    public partial bool IsListening { get; private set; }

    /// <summary>An enabled HELM rule blocks its program.</summary>
    [ObservableProperty]
    public partial bool IsBlocked { get; internal set; }

    /// <summary>No socket open now: active only earlier in the range (drawn dimmed).</summary>
    [ObservableProperty]
    public partial bool IsIdle { get; private set; }

    /// <summary>Right edge of the sparkline: the time of the scan its data comes from.</summary>
    [ObservableProperty]
    public partial DateTimeOffset Now { get; internal set; }

    internal void SetRange(double receivedBytes, double sentBytes, int remotes, ValueFormatter formatter)
    {
        ReceivedBytes = receivedBytes;
        SentBytes = sentBytes;
        Remotes = remotes;
        RemotesText = remotes.ToString(CultureInfo.InvariantCulture);
        RangeText = double.IsNaN(receivedBytes) && double.IsNaN(sentBytes)
            ? SensorFormatter.NotAvailable
            : "↓ " + formatter.Format(receivedBytes, SensorUnit.Byte) + "  ↑ " + formatter.Format(sentBytes, SensorUnit.Byte);
    }

    internal void SetSockets(int open, bool listening)
    {
        OpenSockets = open;
        IsListening = listening;
        IsIdle = open == 0;
    }

    internal void SetRates(double receive, double send, ValueFormatter formatter)
    {
        ReceiveRate = receive;
        SendRate = send;
        ReceiveText = formatter.FormatNetworkRate(receive).ToString();
        SendText = formatter.FormatNetworkRate(send).ToString();
    }
}

/// <summary>A socket open now (Connections view, the selected app's connections).</summary>
public sealed partial class ConnectionRowViewModel : ObservableObject
{
    internal ConnectionRowViewModel(NetworkConnection connection, string appKey, string appName,
        ValueFormatter formatter)
    {
        Connection = connection;
        AppKey = appKey;
        AppName = appName;
        PidText = connection.ProcessId > 0
            ? connection.ProcessId.ToString(CultureInfo.InvariantCulture)
            : SensorFormatter.NotAvailable;
        ProtocolText = NetworkText.Protocol(connection.Protocol);
        StateText = NetworkText.State(connection.State);
        LocalText = NetworkText.Endpoint(connection.Local);
        RemoteText = NetworkText.Endpoint(connection.Remote);
        ReceivedText = connection.ReceivedBytes is { } received
            ? formatter.Format(received, SensorUnit.Byte).ToString()
            : SensorFormatter.NotAvailable;
        SentText = connection.SentBytes is { } sent
            ? formatter.Format(sent, SensorUnit.Byte).ToString()
            : SensorFormatter.NotAvailable;
        IsListening = NetworkText.IsListening(connection);
        HostText = connection.Remote is null ? SensorFormatter.NotAvailable : HostName.ResolvingText;
    }

    public NetworkConnection Connection { get; }

    public string AppKey { get; }

    public string AppName { get; }

    public string PidText { get; }

    public string ProtocolText { get; }

    public string StateText { get; }

    public string LocalText { get; }

    public string RemoteText { get; }

    public string ReceivedText { get; }

    public string SentText { get; }

    public bool IsListening { get; }

    /// <summary>Waiting states (listening, bound, closing) are drawn quieter than open connections.</summary>
    public bool IsQuiet => Connection.State != ConnectionState.Established;

    /// <summary>The remote host's name: resolved in the background, "resolving …", "unresolved", or a dash without a remote.</summary>
    [ObservableProperty]
    public partial string HostText { get; private set; }

    internal void ResolveHost(HostNameCache names)
    {
        if (Connection.Remote is { } remote)
        {
            HostText = names.Lookup(remote.Address).Text;
        }
    }
}

/// <summary>A remote endpoint of the selected app's connection log (now and earlier in the range).</summary>
public sealed partial class ConnectionLogRowViewModel : ObservableObject
{
    private readonly System.Net.IPAddress? _address;

    internal ConnectionLogRowViewModel(ConnectionLogEntry entry, DateTimeOffset now)
    {
        Entry = entry;
        ProtocolText = NetworkText.Protocol(entry.Protocol);
        RemoteText = NetworkText.Endpoint(entry.RemoteAddress, entry.RemotePort);
        FirstSeenText = ValueFormatter.FormatMoment(entry.FirstSeen, now);
        LastSeenText = entry.IsOpen ? "open" : ValueFormatter.FormatAgo(now - entry.LastSeen);
        _address = System.Net.IPAddress.TryParse(entry.RemoteAddress, out var address) ? address : null;
        HostText = _address is null ? HostName.UnresolvedText : HostName.ResolvingText;
    }

    public ConnectionLogEntry Entry { get; }

    public string ProtocolText { get; }

    public string RemoteText { get; }

    /// <summary>When HELM first saw the endpoint.</summary>
    public string FirstSeenText { get; }

    /// <summary>"open" while it is, else how long ago it was last seen.</summary>
    public string LastSeenText { get; }

    public bool IsOpen => Entry.IsOpen;

    [ObservableProperty]
    public partial string HostText { get; private set; }

    internal void ResolveHost(HostNameCache names)
    {
        if (_address is not null)
        {
            HostText = names.Lookup(_address).Text;
        }
    }
}

/// <summary>A firewall rule; HELM's own rules can be removed.</summary>
public sealed class FirewallRuleRowViewModel
{
    internal FirewallRuleRowViewModel(FirewallRule rule, Action<FirewallRuleRowViewModel> remove)
    {
        Rule = rule;
        DirectionText = NetworkText.Direction(rule.Direction);
        ActionText = rule.Action == FirewallAction.Block ? "block" : "allow";
        ProgramText = rule.Program ?? "all programs";
        var ports = rule.LocalPorts is { Length: > 0 } local ? " " + local : "";
        ScopeText = (rule.Protocol is { Length: > 0 } protocol ? protocol : "Any") + ports +
            (rule.RemoteAddresses is { Length: > 0 } remote ? " · " + remote : "");
        RemoveCommand = new RelayCommand(() => remove(this), () => Rule.CreatedByHelm);
    }

    public FirewallRule Rule { get; }

    public string Name => Rule.Name;

    public string DirectionText { get; }

    public string ActionText { get; }

    public string ProgramText { get; }

    /// <summary>"TCP 27036 · LocalSubnet".</summary>
    public string ScopeText { get; }

    public bool IsBlock => Rule.Action == FirewallAction.Block;

    public bool IsDisabled => !Rule.Enabled;

    public bool IsHelm => Rule.CreatedByHelm;

    public IRelayCommand RemoveCommand { get; }
}

/// <summary>A connection the firewall blocked.</summary>
public sealed partial class BlockedRowViewModel : ObservableObject
{
    internal BlockedRowViewModel(BlockedConnection blocked, DateTimeOffset now, string? appName)
    {
        Blocked = blocked;
        TimeText = ValueFormatter.FormatAgo(now - blocked.Time);
        DirectionText = NetworkText.Direction(blocked.Direction);
        ProtocolText = NetworkText.Protocol(blocked.Protocol);
        RemoteText = NetworkText.Endpoint(blocked.Remote);
        LocalText = NetworkText.Endpoint(blocked.Local);
        ProgramText = appName ?? (blocked.Program is { Length: > 0 } program ? Path.GetFileName(program)
            : blocked.ProcessId > 0 ? "PID " + blocked.ProcessId.ToString(CultureInfo.InvariantCulture)
            : "unknown program");
        HostText = blocked.Remote is null ? SensorFormatter.NotAvailable : HostName.ResolvingText;
    }

    public BlockedConnection Blocked { get; }

    /// <summary>"40 s ago".</summary>
    public string TimeText { get; }

    public string DirectionText { get; }

    public string ProtocolText { get; }

    public string RemoteText { get; }

    public string LocalText { get; }

    /// <summary>The application, the program file name, "PID 4120", or "unknown program".</summary>
    public string ProgramText { get; }

    [ObservableProperty]
    public partial string HostText { get; private set; }

    internal void ResolveHost(HostNameCache names)
    {
        if (Blocked.Remote is { } remote)
        {
            HostText = names.Lookup(remote.Address).Text;
        }
    }
}

/// <summary>
/// Tells apart applications that share a name (two installs of the same program): the shortest tail of each one's
/// folder that differs from the others' ("bin" and "Claude_1.0_x64"; "app-1\bin" and "app-2\bin" when the last
/// folders are equal too).
/// </summary>
internal static class AppLocations
{
    private const int MaxDepth = 4;
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>
    /// The location labels of <paramref name="paths"/> (executables of rows with the same name), in order; null for
    /// a row without a path. A single path needs no label.
    /// </summary>
    public static string?[] Labels(IReadOnlyList<string?> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var labels = new string?[paths.Count];
        var folders = new string[paths.Count][];
        var known = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            folders[i] = paths[i] is { Length: > 0 } path
                ? path.Split(Separators, StringSplitOptions.RemoveEmptyEntries)[..^1]
                : [];
            known += paths[i] is { Length: > 0 } ? 1 : 0;
        }

        if (known < 2)
        {
            return labels;
        }

        for (var depth = 1; depth <= MaxDepth; depth++)
        {
            for (var i = 0; i < paths.Count; i++)
            {
                labels[i] = paths[i] is { Length: > 0 } path ? Tail(folders[i], depth, Separator(path)) : null;
            }

            var distinct = labels.Where(static l => l is not null).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (distinct == known)
            {
                break;
            }
        }

        return labels;
    }

    private static char Separator(string path) => path.Contains('\\', StringComparison.Ordinal) ? '\\' : '/';

    private static string Tail(string[] folders, int depth, char separator) => folders.Length == 0
        ? separator.ToString()
        : string.Join(separator, folders[Math.Max(0, folders.Length - depth)..]);
}
