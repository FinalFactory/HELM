using Helm.Core.Platform;

namespace Helm.Core.Sensors.Standard;

/// <summary>Per-interface and total network throughput from any <see cref="INetworkSource"/>.</summary>
public sealed class NetworkSensorProvider : ISensorProvider
{
    private readonly INetworkSource _source;
    private NetworkCounters[] _counters = [];
    private InterfaceState[] _interfaces = [];
    private SensorHandle _totalReceive;
    private SensorHandle _totalSend;

    public NetworkSensorProvider(INetworkSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
    }

    public string Name => "network";

    public TimeSpan MinimumInterval => TimeSpan.Zero;

    public void Discover(ISensorRegistrar registrar)
    {
        var interfaces = _source.Interfaces;
        var fields = _source.SupportedFields;

        // Rate state survives rediscovery for interfaces that stayed (a VPN or container interface coming and going
        // must not blank the others).
        var previous = new Dictionary<string, InterfaceState>(StringComparer.Ordinal);
        foreach (var state in _interfaces)
        {
            previous.TryAdd(state.Key, state);
        }

        _counters = new NetworkCounters[interfaces.Count];
        _interfaces = new InterfaceState[interfaces.Count];

        registrar.AddComponent(new ComponentInfo(ComponentIds.Network, ComponentKind.Network, "Network",
            ComponentIds.System));
        var hasBytes = (fields & NetworkCounterFields.Bytes) != 0;
        _totalReceive = hasBytes
            ? registrar.AddSensor(new SensorInfo(ComponentIds.Network, "receive", "Receive", SensorKind.DataRate,
                SensorRole.NetworkTotalReceiveRate))
            : default;
        _totalSend = hasBytes
            ? registrar.AddSensor(new SensorInfo(ComponentIds.Network, "send", "Send", SensorKind.DataRate,
                SensorRole.NetworkTotalSendRate))
            : default;

        var ids = new ComponentIdSet();
        for (var i = 0; i < interfaces.Count; i++)
        {
            var info = interfaces[i];
            var id = ids.Claim(ComponentIds.NetworkInterface(info.Key));
            var properties = new Dictionary<string, string>
            {
                [ComponentProperties.Key] = info.Key,
                [ComponentProperties.InterfaceKind] = info.Kind.ToString(),
            };
            if (info.Description is not null)
            {
                properties[ComponentProperties.Description] = info.Description;
            }

            registrar.AddComponent(new ComponentInfo(id, ComponentKind.NetworkInterface, info.Name,
                ComponentIds.Network, properties));

            ref var state = ref _interfaces[i];
            if (previous.Remove(info.Key, out var kept))
            {
                state = kept;
            }

            state.Key = info.Key;
            state.CountsTowardTotal = info.CountsTowardTotal;
            state.StaticLinkSpeed = info.LinkSpeedBitsPerSecond;
            state.Receive = state.Send = state.ReceivePackets = state.SendPackets = state.LinkSpeed = default;
            if (hasBytes)
            {
                state.Receive = registrar.AddSensor(new SensorInfo(id, "receive", "Receive", SensorKind.DataRate,
                    SensorRole.NetworkReceiveRate));
                state.Send = registrar.AddSensor(new SensorInfo(id, "send", "Send", SensorKind.DataRate,
                    SensorRole.NetworkSendRate));
            }

            if ((fields & NetworkCounterFields.Packets) != 0)
            {
                state.ReceivePackets = registrar.AddSensor(new SensorInfo(id, "receive-packets", "Packets received",
                    SensorKind.Rate));
                state.SendPackets = registrar.AddSensor(new SensorInfo(id, "send-packets", "Packets sent",
                    SensorKind.Rate));
            }

            // Link speed is a capacity, stored like every data rate in bytes per second.
            state.ReadsLinkSpeed = (fields & NetworkCounterFields.LinkSpeed) != 0 &&
                info.Kind != NetworkInterfaceKind.Loopback;
            if (state.ReadsLinkSpeed || (info.LinkSpeedBitsPerSecond is not null &&
                    info.Kind != NetworkInterfaceKind.Loopback))
            {
                state.LinkSpeed = registrar.AddSensor(new SensorInfo(id, "link-speed", "Link speed",
                    SensorKind.DataRate));
            }
        }
    }

    public SampleStatus Sample(SensorWriter writer, in SampleContext context)
    {
        switch (_source.Read(_counters))
        {
            case DeviceReadStatus.Failed:
                return SampleStatus.Failed;
            case DeviceReadStatus.Changed:
                // Nothing was read and no rate state advanced: the engine rediscovers and samples again this tick.
                return SampleStatus.TopologyChanged;
        }

        var totals = new RateTotals();
        for (var i = 0; i < _interfaces.Length; i++)
        {
            ref var state = ref _interfaces[i];
            ref readonly var counters = ref _counters[i];

            var receive = state.ReceiveRate.Update(counters.ReceivedBytes, context);
            var send = state.SendRate.Update(counters.SentBytes, context);
            var receivePackets = state.ReceivePacketRate.Update(counters.ReceivedPackets, context);
            var sendPackets = state.SendPacketRate.Update(counters.SentPackets, context);

            if (state.Receive.IsValid)
            {
                writer.Set(state.Receive, receive);
                writer.Set(state.Send, send);
            }

            if (state.ReceivePackets.IsValid)
            {
                writer.Set(state.ReceivePackets, receivePackets);
                writer.Set(state.SendPackets, sendPackets);
            }

            if (state.LinkSpeed.IsValid)
            {
                var bitsPerSecond = state.ReadsLinkSpeed ? counters.LinkSpeedBitsPerSecond : state.StaticLinkSpeed ?? 0;
                if (bitsPerSecond > 0)
                {
                    writer.Set(state.LinkSpeed, bitsPerSecond / 8.0);
                }
            }

            if (state.CountsTowardTotal)
            {
                totals.Add(receive, send);
            }
        }

        totals.Write(writer, _totalReceive, _totalSend);
        return SampleStatus.Ok;
    }

    public void Dispose()
    {
        // The source is owned by PlatformServices.
    }

    private struct InterfaceState
    {
        public string Key;
        public bool CountsTowardTotal;
        public bool ReadsLinkSpeed;
        public ulong? StaticLinkSpeed;
        public SensorHandle Receive, Send, ReceivePackets, SendPackets, LinkSpeed;
        public CounterRate ReceiveRate, SendRate, ReceivePacketRate, SendPacketRate;
    }
}
