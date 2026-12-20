using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.ViewModels.SystemLists;

namespace Helm.App.ViewModels.Network;

/// <summary>
/// The Connections view of Network activity: every socket open now with its application, sortable by any column and
/// filtered by text (application, PID, protocol, state, addresses, host name).
/// </summary>
public sealed partial class ConnectionsTableViewModel : ObservableObject
{
    private readonly ColumnSort _sort;
    private IReadOnlyList<ConnectionRowViewModel> _all = [];

    internal ConnectionsTableViewModel()
    {
        _sort = new ColumnSort(
        [
            ("app", "APP", false), ("pid", "PID", true), ("protocol", "PROTO", false), ("state", "STATE", false),
            ("local", "LOCAL", false), ("remote", "REMOTE", false), ("host", "HOST", false),
            ("received", "RECEIVED", true), ("sent", "SENT", true),
        ], "app", Rebuild);
    }

    public ListColumnViewModel AppColumn => _sort["app"];
    public ListColumnViewModel PidColumn => _sort["pid"];
    public ListColumnViewModel ProtocolColumn => _sort["protocol"];
    public ListColumnViewModel StateColumn => _sort["state"];
    public ListColumnViewModel LocalColumn => _sort["local"];
    public ListColumnViewModel RemoteColumn => _sort["remote"];
    public ListColumnViewModel HostColumn => _sort["host"];
    public ListColumnViewModel ReceivedColumn => _sort["received"];
    public ListColumnViewModel SentColumn => _sort["sent"];

    /// <summary>The filtered, sorted rows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoMatches))]
    public partial IReadOnlyList<ConnectionRowViewModel> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    /// <summary>"312 sockets · 87 established · 24 listening", or the match count while filtering.</summary>
    [ObservableProperty]
    public partial string CountText { get; private set; } = "";

    /// <summary>A filter is set and nothing matches it.</summary>
    public bool HasNoMatches => Rows.Count == 0 && _all.Count > 0;

    /// <summary>All rows of the last scan.</summary>
    internal IReadOnlyList<ConnectionRowViewModel> All => _all;

    internal void Set(IReadOnlyList<ConnectionRowViewModel> rows)
    {
        _all = rows;
        Rebuild();
    }

    /// <summary>Host names arrived: a sort or filter on them may now order differently.</summary>
    internal void HostsChanged()
    {
        if (_sort.Current.Key == "host" || FilterText.Trim().Length > 0)
        {
            Rebuild();
        }
    }

    partial void OnFilterTextChanged(string value) => Rebuild();

    private void Rebuild()
    {
        var filter = FilterText.Trim();
        var shown = new List<ConnectionRowViewModel>(_all.Count);
        foreach (var row in _all)
        {
            if (filter.Length == 0 || Matches(row, filter))
            {
                shown.Add(row);
            }
        }

        _sort.Apply(shown, Compare, static (a, b) =>
        {
            var order = string.Compare(a.AppName, b.AppName, StringComparison.OrdinalIgnoreCase);
            return order != 0 ? order : string.Compare(a.LocalText, b.LocalText, StringComparison.Ordinal);
        });
        if (!Lists.SameItems(shown, Rows))
        {
            Rows = shown;
        }

        var established = _all.Count(static r => r.Connection.State == Core.Network.ConnectionState.Established);
        var listening = _all.Count(static r => r.IsListening);
        CountText = (filter.Length > 0 ? shown.Count.ToString(CultureInfo.InvariantCulture) + " of " : "") +
            _all.Count.ToString(CultureInfo.InvariantCulture) + " sockets · " +
            established.ToString(CultureInfo.InvariantCulture) + " established · " +
            listening.ToString(CultureInfo.InvariantCulture) + " listening";
    }

    private static bool Matches(ConnectionRowViewModel row, string filter) =>
        row.AppName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.PidText == filter ||
        row.ProtocolText.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
        row.StateText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.LocalText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.RemoteText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        row.HostText.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private int Compare(ConnectionRowViewModel a, ConnectionRowViewModel b, string column) => column switch
    {
        "pid" => a.Connection.ProcessId.CompareTo(b.Connection.ProcessId),
        "protocol" => a.Connection.Protocol.CompareTo(b.Connection.Protocol),
        "state" => NetworkText.StateRank(a.Connection.State).CompareTo(NetworkText.StateRank(b.Connection.State)),
        "local" => CompareEndpoints(a.Connection.Local, b.Connection.Local),
        "remote" => CompareEndpoints(a.Connection.Remote, b.Connection.Remote),
        "host" => string.Compare(a.HostText, b.HostText, StringComparison.OrdinalIgnoreCase),
        "received" => _sort.CompareNumbers(Bytes(a.Connection.ReceivedBytes), Bytes(b.Connection.ReceivedBytes)),
        "sent" => _sort.CompareNumbers(Bytes(a.Connection.SentBytes), Bytes(b.Connection.SentBytes)),
        _ => string.Compare(a.AppName, b.AppName, StringComparison.OrdinalIgnoreCase),
    };

    private static double Bytes(ulong? bytes) => bytes is { } value ? value : double.NaN;

    /// <summary>By address bytes (so 10.0.0.9 sorts before 10.0.0.10), then port; no endpoint sorts last.</summary>
    private static int CompareEndpoints(System.Net.IPEndPoint? a, System.Net.IPEndPoint? b)
    {
        if (a is null || b is null)
        {
            return a is null == b is null ? 0 : a is null ? 1 : -1;
        }

        var x = a.Address.MapToIPv6().GetAddressBytes();
        var y = b.Address.MapToIPv6().GetAddressBytes();
        var order = x.AsSpan().SequenceCompareTo(y);
        return order != 0 ? order : a.Port.CompareTo(b.Port);
    }
}
