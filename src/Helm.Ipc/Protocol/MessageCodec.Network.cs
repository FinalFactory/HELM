using System.Net;
using Helm.Core.History;
using Helm.Core.Network;

namespace Helm.Ipc.Protocol;

// Network activity and firewall messages (docs/collector.md, types 50–59).
public static partial class MessageCodec
{
    /// <summary>Smallest endpoint: address length byte, 4 address bytes, port.</summary>
    private const int EndPointMin = 1 + 4 + 4;

    private const int ConnectionMin = 1 + EndPointMin + 1 + 1 + 4 + 1 + 1;
    private const int AppTrafficMin = (2 * StringMin) + 8 + 8 + 4;
    private const int LogEntryMin = (2 * StringMin) + 1 + StringMin + 4 + TimeBytes + TimeBytes + 1;
    private const int RuleMin = (2 * StringMin) + 1 + 1 + 1 + (4 * StringMin) + 1;
    private const int BlockedMin = TimeBytes + 1 + 1 + 1 + 1 + 4 + StringMin;

    /// <summary>Id prefixes of <see cref="MessageType.NetworkTrafficRead"/> entries.</summary>
    private const string ReceivePrefix = "rx|";
    private const string SendPrefix = "tx|";

    // ---- Connections -------------------------------------------------------------------------------------------

    /// <summary>Sockets, or null when the platform cannot list them.</summary>
    public static void Write(MessageWriter writer, IReadOnlyList<NetworkConnection>? connections)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(connections is not null);
        if (connections is null)
        {
            return;
        }

        writer.WriteCount(connections.Count);
        foreach (var c in connections)
        {
            writer.WriteByte((byte)c.Protocol);
            WriteEndPoint(writer, c.Local);
            WriteOptionalEndPoint(writer, c.Remote);
            writer.WriteByte((byte)c.State);
            writer.WriteInt32(c.ProcessId);
            WriteOptionalUInt64(writer, c.ReceivedBytes);
            WriteOptionalUInt64(writer, c.SentBytes);
        }
    }

    public static NetworkConnection[]? ReadConnections(ref MessageReader reader)
    {
        if (!reader.ReadBool())
        {
            return null;
        }

        var count = reader.ReadCount(ConnectionMin);
        var connections = new NetworkConnection[count];
        for (var i = 0; i < count; i++)
        {
            connections[i] = new NetworkConnection(reader.ReadEnum8<TransportProtocol>(), ReadEndPoint(ref reader),
                ReadOptionalEndPoint(ref reader), reader.ReadEnum8<ConnectionState>(), reader.ReadInt32(),
                ReadOptionalUInt64(ref reader), ReadOptionalUInt64(ref reader));
        }

        return connections;
    }

    // ---- Network activity --------------------------------------------------------------------------------------

    public static void Write(MessageWriter writer, NetworkActivityInfoMessage info)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(info);
        writer.WriteBool(info.MeasuresTraffic);
        WriteTiers(writer, info.Tiers);
    }

    public static NetworkActivityInfoMessage ReadNetworkActivityInfo(ref MessageReader reader) =>
        new(reader.ReadBool(), ReadTiers(ref reader));

    /// <summary>A time (the <c>since</c> of <see cref="MessageType.NetworkApps"/> and <see cref="MessageType.BlockedConnections"/>).</summary>
    public static void WriteTime(MessageWriter writer, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteTime(time);
    }

    public static DateTimeOffset ReadTime(ref MessageReader reader) => reader.ReadTime();

    public static void Write(MessageWriter writer, IReadOnlyList<AppTraffic> apps)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(apps);
        writer.WriteCount(apps.Count);
        foreach (var app in apps)
        {
            writer.WriteString(app.AppKey);
            writer.WriteString(app.Name);
            writer.WriteDouble(app.ReceivedBytes);
            writer.WriteDouble(app.SentBytes);
            writer.WriteInt32(app.Connections);
        }
    }

    public static AppTraffic[] ReadAppTraffic(ref MessageReader reader)
    {
        var count = reader.ReadCount(AppTrafficMin);
        var apps = new AppTraffic[count];
        for (var i = 0; i < count; i++)
        {
            apps[i] = new AppTraffic(reader.ReadId(), reader.ReadString(), reader.ReadDouble(), reader.ReadDouble(),
                reader.ReadInt32(0, int.MaxValue));
        }

        return apps;
    }

    public static void Write(MessageWriter writer, ConnectionLogRequest request)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(request);
        writer.WriteTime(request.Since);
        writer.WriteString(request.AppKey);
    }

    public static ConnectionLogRequest ReadConnectionLogRequest(ref MessageReader reader)
    {
        var since = reader.ReadTime();
        var app = reader.ReadNullableString();
        return app is not null && string.IsNullOrWhiteSpace(app)
            ? throw new ProtocolException("Empty application key.")
            : new ConnectionLogRequest(since, app);
    }

    public static void Write(MessageWriter writer, IReadOnlyList<ConnectionLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(entries);
        writer.WriteCount(entries.Count);
        foreach (var entry in entries)
        {
            writer.WriteString(entry.AppKey);
            writer.WriteString(entry.Name);
            writer.WriteByte((byte)entry.Protocol);
            writer.WriteString(entry.RemoteAddress);
            writer.WriteInt32(entry.RemotePort);
            writer.WriteTime(entry.FirstSeen);
            writer.WriteTime(entry.LastSeen);
            writer.WriteBool(entry.IsOpen);
        }
    }

    public static ConnectionLogEntry[] ReadConnectionLog(ref MessageReader reader)
    {
        var count = reader.ReadCount(LogEntryMin);
        var entries = new ConnectionLogEntry[count];
        for (var i = 0; i < count; i++)
        {
            entries[i] = new ConnectionLogEntry(reader.ReadId(), reader.ReadString(), reader.ReadEnum8<TransportProtocol>(),
                reader.ReadString(), reader.ReadInt32(0, ushort.MaxValue), reader.ReadTime(), reader.ReadTime(),
                reader.ReadBool());
        }

        return entries;
    }

    /// <summary>The id of one application's traffic in <see cref="MessageType.NetworkTrafficRead"/>.</summary>
    public static string TrafficId(string appKey, TrafficDirection direction)
    {
        ArgumentException.ThrowIfNullOrEmpty(appKey);
        return (direction == TrafficDirection.Send ? SendPrefix : ReceivePrefix) + appKey;
    }

    /// <summary>Splits a <see cref="TrafficId"/>; false for anything else.</summary>
    public static bool TryParseTrafficId(string id, out string appKey, out TrafficDirection direction)
    {
        ArgumentNullException.ThrowIfNull(id);
        appKey = "";
        direction = TrafficDirection.Receive;
        if (id.Length <= ReceivePrefix.Length)
        {
            return false;
        }

        if (id.StartsWith(ReceivePrefix, StringComparison.Ordinal))
        {
            direction = TrafficDirection.Receive;
        }
        else if (id.StartsWith(SendPrefix, StringComparison.Ordinal))
        {
            direction = TrafficDirection.Send;
        }
        else
        {
            return false;
        }

        appKey = id[ReceivePrefix.Length..];
        return true;
    }

    // ---- Firewall ----------------------------------------------------------------------------------------------

    /// <summary>The firewall, or null when the collector has no access to it.</summary>
    public static void Write(MessageWriter writer, FirewallInfo? info)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(info is not null);
        if (info is null)
        {
            return;
        }

        writer.WriteString(info.Name);
        WriteOptionalBool(writer, info.Enabled);
        writer.WriteBool(info.CanModify);
        writer.WriteBool(info.CanListBlocked);
        writer.WriteStrings(info.Notes.ToArray());
    }

    public static FirewallInfo? ReadFirewall(ref MessageReader reader) =>
        reader.ReadBool()
            ? new FirewallInfo(reader.ReadString(), ReadOptionalBool(ref reader), reader.ReadBool(), reader.ReadBool(),
                reader.ReadStrings())
            : null;

    /// <summary>Firewall rules, or null when they cannot be read.</summary>
    public static void Write(MessageWriter writer, IReadOnlyList<FirewallRule>? rules)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(rules is not null);
        if (rules is null)
        {
            return;
        }

        writer.WriteCount(rules.Count);
        foreach (var rule in rules)
        {
            writer.WriteString(rule.Id);
            writer.WriteString(rule.Name);
            writer.WriteBool(rule.Enabled);
            writer.WriteByte((byte)rule.Direction);
            writer.WriteByte((byte)rule.Action);
            writer.WriteString(rule.Program);
            writer.WriteString(rule.Protocol);
            writer.WriteString(rule.LocalPorts);
            writer.WriteString(rule.RemoteAddresses);
            writer.WriteBool(rule.CreatedByHelm);
        }
    }

    public static FirewallRule[]? ReadFirewallRules(ref MessageReader reader)
    {
        if (!reader.ReadBool())
        {
            return null;
        }

        var count = reader.ReadCount(RuleMin);
        var rules = new FirewallRule[count];
        for (var i = 0; i < count; i++)
        {
            rules[i] = new FirewallRule(reader.ReadString(), reader.ReadString(), reader.ReadBool(),
                reader.ReadEnum8<FirewallDirection>(), reader.ReadEnum8<FirewallAction>(), reader.ReadNullableString(),
                reader.ReadNullableString(), reader.ReadNullableString(), reader.ReadNullableString(), reader.ReadBool());
        }

        return rules;
    }

    /// <summary>Blocked connections, or null when they cannot be listed.</summary>
    public static void Write(MessageWriter writer, IReadOnlyList<BlockedConnection>? blocked)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteBool(blocked is not null);
        if (blocked is null)
        {
            return;
        }

        writer.WriteCount(blocked.Count);
        foreach (var b in blocked)
        {
            writer.WriteTime(b.Time);
            writer.WriteByte((byte)b.Direction);
            writer.WriteByte((byte)b.Protocol);
            WriteOptionalEndPoint(writer, b.Local);
            WriteOptionalEndPoint(writer, b.Remote);
            writer.WriteInt32(b.ProcessId);
            writer.WriteString(b.Program);
        }
    }

    public static BlockedConnection[]? ReadBlockedConnections(ref MessageReader reader)
    {
        if (!reader.ReadBool())
        {
            return null;
        }

        var count = reader.ReadCount(BlockedMin);
        var blocked = new BlockedConnection[count];
        for (var i = 0; i < count; i++)
        {
            blocked[i] = new BlockedConnection(reader.ReadTime(), reader.ReadEnum8<FirewallDirection>(),
                reader.ReadEnum8<TransportProtocol>(), ReadOptionalEndPoint(ref reader), ReadOptionalEndPoint(ref reader),
                reader.ReadInt32(), reader.ReadNullableString());
        }

        return blocked;
    }

    public static void Write(MessageWriter writer, BlockProgramRequest request)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(request);
        writer.WriteString(request.Program);
        writer.WriteByte((byte)request.Direction);
    }

    public static BlockProgramRequest ReadBlockProgram(ref MessageReader reader) =>
        new(reader.ReadId(), reader.ReadEnum8<FirewallDirection>());

    /// <summary>An id (<see cref="MessageType.RemoveFirewallRule"/>).</summary>
    public static void WriteId(MessageWriter writer, string id)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        writer.WriteString(id);
    }

    public static string ReadId(ref MessageReader reader) => reader.ReadId();

    // ---- Shared pieces -----------------------------------------------------------------------------------------

    private static void WriteTiers(MessageWriter writer, IReadOnlyList<HistoryTier> tiers)
    {
        writer.WriteCount(tiers.Count);
        foreach (var tier in tiers)
        {
            writer.WriteTimeSpan(tier.Resolution);
            writer.WriteInt32(tier.Capacity);
        }
    }

    /// <summary>History tiers with the store's rules: at most <see cref="HistoryStore.MaxTiers"/>, positive increasing resolutions.</summary>
    private static HistoryTier[] ReadTiers(ref MessageReader reader)
    {
        var count = reader.ReadCount(12, HistoryStore.MaxTiers);
        var tiers = new HistoryTier[count];
        for (var i = 0; i < count; i++)
        {
            var resolution = reader.ReadTimeSpan();
            var capacity = reader.ReadInt32(1, int.MaxValue);
            if (resolution <= TimeSpan.Zero || (i > 0 && resolution <= tiers[i - 1].Resolution))
            {
                throw new ProtocolException("History tiers must have positive, increasing resolutions.");
            }

            tiers[i] = new HistoryTier(resolution, capacity);
        }

        return tiers;
    }

    /// <summary><c>u8</c> address length (4 or 16), the address bytes, <c>u32</c> IPv6 scope id (16 only), <c>i32</c> port.</summary>
    private static void WriteEndPoint(MessageWriter writer, IPEndPoint endPoint)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!endPoint.Address.TryWriteBytes(bytes, out var length))
        {
            throw new ArgumentException("The endpoint's address cannot be encoded.", nameof(endPoint));
        }

        writer.WriteByte((byte)length);
        foreach (var b in bytes[..length])
        {
            writer.WriteByte(b);
        }

        if (length == 16)
        {
            writer.WriteUInt32((uint)endPoint.Address.ScopeId);
        }

        writer.WriteInt32(endPoint.Port);
    }

    private static IPEndPoint ReadEndPoint(ref MessageReader reader)
    {
        var length = reader.ReadByte();
        if (length is not (4 or 16))
        {
            throw new ProtocolException($"Invalid address length {length}.");
        }

        Span<byte> bytes = stackalloc byte[16];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = reader.ReadByte();
        }

        var address = length == 4 ? new IPAddress(bytes[..4]) : new IPAddress(bytes, reader.ReadUInt32());
        var port = reader.ReadInt32(IPEndPoint.MinPort, IPEndPoint.MaxPort);
        return new IPEndPoint(address, port);
    }

    private static void WriteOptionalEndPoint(MessageWriter writer, IPEndPoint? endPoint)
    {
        writer.WriteBool(endPoint is not null);
        if (endPoint is not null)
        {
            WriteEndPoint(writer, endPoint);
        }
    }

    private static IPEndPoint? ReadOptionalEndPoint(ref MessageReader reader) =>
        reader.ReadBool() ? ReadEndPoint(ref reader) : null;

    private static void WriteOptionalUInt64(MessageWriter writer, ulong? value)
    {
        writer.WriteBool(value is not null);
        if (value is { } v)
        {
            writer.WriteUInt64(v);
        }
    }

    private static ulong? ReadOptionalUInt64(ref MessageReader reader) => reader.ReadBool() ? reader.ReadUInt64() : null;
}
