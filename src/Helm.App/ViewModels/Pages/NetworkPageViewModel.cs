using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Helm.App.Formatting;
using Helm.App.ViewModels.Processes;
using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Runtime;

namespace Helm.App.ViewModels.Pages;

/// <summary>One network interface: name, kind, link speed, receive and send rates with sparklines.</summary>
public sealed partial class NetworkInterfaceViewModel : ObservableObject
{
    private readonly SensorDescriptor? _receive;
    private readonly SensorDescriptor? _send;
    private readonly SensorDescriptor? _linkSpeed;
    private readonly SensorDescriptor[] _others;

    internal NetworkInterfaceViewModel(HardwareComponent component, SensorCatalog catalog, IHistoryReader history,
        Color color)
    {
        Id = component.Id;
        Name = component.Name;
        Description = component.GetProperty(ComponentProperties.Description) is { Length: > 0 } description &&
            description != component.Name
                ? description
                : "";
        KindText = component.GetProperty(ComponentProperties.InterfaceKind) is { Length: > 0 } kind
            ? kind
            : SensorFormatter.NotAvailable;
        History = history;
        Color = color;
        _receive = catalog.FindFirst(component.Id, SensorRole.NetworkReceiveRate);
        _send = catalog.FindFirst(component.Id, SensorRole.NetworkSendRate);
        catalog.TryGetSensor(SensorId.Create(component.Id, "link-speed"), out _linkSpeed);
        _others = SensorPageSupport.Others(catalog, component.Id, _receive, _send, _linkSpeed);
        ReceiveSensor = _receive?.Id;
        SendSensor = _send?.Id;
    }

    public ComponentId Id { get; }

    public string Name { get; }

    /// <summary>Adapter description when it adds something to the name, else empty.</summary>
    public string Description { get; }

    /// <summary>Ethernet, Wireless, Loopback, Tunnel, Virtual, Cellular, Other.</summary>
    public string KindText { get; }

    public IHistoryReader History { get; }

    public Color Color { get; }

    public SensorId? ReceiveSensor { get; }

    public SensorId? SendSensor { get; }

    [ObservableProperty]
    public partial string ReceiveText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string SendText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string LinkSpeedText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Other sensors of the interface (packets, platform extras), as one line.</summary>
    [ObservableProperty]
    public partial string ExtraText { get; private set; } = "";

    /// <summary>The sub-line under the name: adapter description, then the extras.</summary>
    [ObservableProperty]
    public partial string DetailText { get; private set; } = "";

    /// <summary>No traffic and no link speed: disconnected or down; drawn dimmed.</summary>
    [ObservableProperty]
    public partial bool IsDown { get; private set; }

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    internal IEnumerable<SensorDescriptor> Sensors =>
        new[] { _receive, _send, _linkSpeed }.OfType<SensorDescriptor>().Concat(_others);

    internal void Update(SensorSnapshot snapshot, ValueFormatter formatter, DateTimeOffset now)
    {
        var receive = SensorPageSupport.Value(snapshot, _receive);
        var send = SensorPageSupport.Value(snapshot, _send);
        var link = SensorPageSupport.Value(snapshot, _linkSpeed);
        ReceiveText = formatter.FormatNetworkRate(receive).ToString();
        SendText = formatter.FormatNetworkRate(send).ToString();
        LinkSpeedText = link.TryGet(out var speed) && speed > 0
            ? formatter.FormatNetworkRate(link).ToString()
            : SensorFormatter.NotAvailable;
        ExtraText = SensorPageSupport.FormatLine(snapshot, _others, formatter);
        DetailText = SensorPageSupport.Join(Description, ExtraText);
        IsDown = !HasTraffic(receive) && !HasTraffic(send) && !(link.TryGet(out var s) && s > 0);
        Now = now;
    }

    private static bool HasTraffic(SensorValue value) => value.TryGet(out var rate) && rate > 0;
}

/// <summary>
/// The Network page: total receive and send on the shared time axis, and one row per interface (components of kind
/// <see cref="ComponentKind.NetworkInterface"/> under <see cref="ComponentIds.Network"/>) with link speed and rates.
/// Rates are shown in bits or bytes per second as the user chose. Extra sensors a platform puts on the network
/// component appear as tiles.
/// </summary>
public sealed partial class NetworkPageViewModel : DevicePageViewModel
{
    private SensorDescriptor? _receive;
    private SensorDescriptor? _send;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the Avalonia dispatcher.</param>
    public NetworkPageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("network", "Network", session, post)
    {
        FormatRate = value => Formatter.FormatNetworkRate(value).ToString();
        Refresh();
    }

    [ObservableProperty]
    public partial IReadOnlyList<NetworkInterfaceViewModel> Interfaces { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<SensorTileViewModel> Extras { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasExtras { get; private set; }

    [ObservableProperty]
    public partial string InterfaceCountText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial SensorId? ReceiveSensor { get; private set; }

    [ObservableProperty]
    public partial SensorId? SendSensor { get; private set; }

    [ObservableProperty]
    public partial string ReceiveValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string ReceiveUnit { get; private set; } = "";

    [ObservableProperty]
    public partial string SendValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string SendUnit { get; private set; } = "";

    /// <summary>Why the interface list is empty, or empty when it is not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string EmptyText { get; private set; } = "";

    public bool IsEmpty => EmptyText.Length > 0;

    public Color NetworkColor => Palette.Network;

    public Func<double, string> FormatRate { get; }

    protected override IEnumerable<SensorDescriptor> ShownSensors() =>
        new[] { _receive, _send }.OfType<SensorDescriptor>()
            .Concat(Interfaces.SelectMany(static i => i.Sensors))
            .Concat(Extras.Select(static e => e.Descriptor));

    protected override void Rebuild(SensorCatalog catalog)
    {
        _receive = catalog.FindFirst(ComponentIds.Network, SensorRole.NetworkTotalReceiveRate) ??
            catalog.FindFirst(SensorRole.NetworkTotalReceiveRate);
        _send = catalog.FindFirst(ComponentIds.Network, SensorRole.NetworkTotalSendRate) ??
            catalog.FindFirst(SensorRole.NetworkTotalSendRate);
        ReceiveSensor = _receive?.Id;
        SendSensor = _send?.Id;
        OnPropertyChanged(nameof(NetworkColor));

        var interfaces = new List<NetworkInterfaceViewModel>();
        foreach (var component in catalog.GetChildren(ComponentIds.Network))
        {
            if (component.Kind == ComponentKind.NetworkInterface)
            {
                interfaces.Add(new NetworkInterfaceViewModel(component, catalog, History, Palette.Network));
            }
        }

        Interfaces = interfaces;
        InterfaceCountText = SensorPageSupport.IsCollecting(catalog) ? SensorFormatter.NotAvailable
            : ValueFormatter.FormatCount(interfaces.Count);
        Extras = SensorPageSupport.Others(catalog, ComponentIds.Network, _receive, _send)
            .Select(s => new SensorTileViewModel(s, History, Palette.Network))
            .ToArray();
        HasExtras = Extras.Count > 0;
        EmptyText = interfaces.Count > 0
            ? ""
            : SensorPageSupport.IsCollecting(catalog)
                ? SensorPageSupport.Collecting
            : _receive is null
                ? "Network counters are not available on this platform."
                : "This platform reports totals only, no network interfaces.";
    }

    protected override void Update(SensorSnapshot snapshot)
    {
        var receive = Formatter.FormatNetworkRate(SensorPageSupport.Value(snapshot, _receive));
        var send = Formatter.FormatNetworkRate(SensorPageSupport.Value(snapshot, _send));
        ReceiveValue = receive.Number;
        ReceiveUnit = receive.Unit;
        SendValue = send.Number;
        SendUnit = send.Unit;
        foreach (var row in Interfaces)
        {
            row.Update(snapshot, Formatter, Now);
        }

        foreach (var tile in Extras)
        {
            tile.Update(snapshot, Formatter, Now);
        }
    }
}
