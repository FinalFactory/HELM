using System.Net;
using Helm.Core.History;
using Helm.Core.Network;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Tests;

/// <summary>The extended process values and the network activity and firewall messages round-trip with every field.</summary>
public sealed class NetworkCodecTests
{
    private static readonly DateTimeOffset Time = new(2026, 10, 11, 9, 15, 0, 250, TimeSpan.FromHours(2));

    internal static ProcessExtendedInfo SampleExtended(int seed = 0) => new()
    {
        CpuTime = TimeSpan.FromSeconds(1234.5 + seed),
        PeakWorkingSetBytes = ulong.MaxValue - (ulong)seed,
        PrivateBytesDelta = -4096 - seed,
        WorkingSetDelta = long.MaxValue,
        PageFaultRate = 12.5,
        CommitBytes = 1UL << 40,
        PagedPoolBytes = 300,
        NonPagedPoolBytes = 40,
        BasePriority = 13,
        SessionId = 2,
        IoOtherRate = double.NaN,
        IoReadOperationRate = 0,
        IoWriteOperationRate = double.PositiveInfinity,
        IoOtherOperationRate = 1e-3,
        Status = ProcessStatus.Suspended,
        GdiObjects = 120,
        UserObjects = 34,
        GpuPercent = 55.5,
        GpuEngine = "VideoDecode",
        GpuDedicatedBytes = 1 << 30,
        GpuSharedBytes = 5,
        NetworkReceiveRate = 1e6,
        NetworkSendRate = double.NaN,
        IsElevated = seed % 2 == 0 ? true : null,
        Architecture = ProcessArchitecture.Arm64,
        Description = "Ünïcödé app description",
        IoReadBytesTotal = 1UL << 41,
        IoWriteBytesTotal = 7,
        IoOtherBytesTotal = ulong.MaxValue,
        IoReadOperationsTotal = 123_456,
        IoWriteOperationsTotal = 0,
        IoOtherOperationsTotal = 42,
        PageFaultsTotal = 9_876_543 + (ulong)seed,
        SessionUserName = "Flö",
        Services = seed % 2 == 0 ? "Dnscache, nsi" : null,
    };

    // Bytes of one process's entry in the appended cumulative-counter block: the presence flag and seven counters.
    private const int TotalsEntryBytes = 1 + (7 * sizeof(ulong));

    // Bytes of one process's entry in the appended origin block: the presence flag and two strings (length + UTF-8).
    private static int OriginsEntryBytes(ProcessExtendedInfo x) =>
        1 + StringBytes(x.SessionUserName) + StringBytes(x.Services);

    private static int StringBytes(string? value) =>
        sizeof(int) + (value is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(value));

    internal static NetworkConnection[] SampleConnections() =>
    [
        new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Parse("192.168.1.10"), 50_123),
            new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443), ConnectionState.Established, 4242, 10_000, 2_000),
        new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.IPv6Any, 8080), null, ConnectionState.Listen, 0),
        new(TransportProtocol.Udp, new IPEndPoint(IPAddress.Parse("fe80::1%3"), 5353), null, ConnectionState.Bound, 99,
            null, 7),
        new(TransportProtocol.Tcp, new IPEndPoint(IPAddress.Parse("::ffff:10.0.0.1"), 1), new IPEndPoint(IPAddress.Loopback, 65535),
            ConnectionState.TimeWait, 0),
    ];

    private static T RoundTrip<T>(MessageType type, T value, Action<MessageWriter, T> write, PayloadDecoder<T> read)
    {
        var writer = new MessageWriter();
        writer.Start(type, 7);
        write(writer, value);
        var bytes = writer.ToArray();
        var reader = new MessageReader(bytes.AsSpan(IpcProtocol.HeaderBytes));
        var decoded = read(ref reader);
        Assert.Equal(0, reader.Remaining);

        writer.Start(type, 7);
        write(writer, decoded);
        Assert.Equal(bytes, writer.ToArray());
        return decoded;
    }

    [Fact]
    public void Extended_process_values_round_trip()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime | ProcessFields.Gpu | ProcessFields.Network |
            ProcessFields.GuiObjects | ProcessFields.Status,
        [
            new ProcessInfo(1, 0, 10, "a", null, null, "a", 1, 2, 3, 4, 5, 6, 7, null, ProcessFields.GuiObjects,
                SampleExtended()),
            new ProcessInfo(2, 0, 20, "b", null, null, "b", 1, 2, 3, 4, 5, 6, 7),
            new ProcessInfo(3, 0, 30, "c", null, null, "c", 1, 2, 3, 4, 5, 6, 7, null, ProcessFields.None,
                new ProcessExtendedInfo()),
        ]);

        var decoded = RoundTrip(MessageType.Processes, snapshot, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r));

        Assert.Equal(snapshot.Fields, decoded.Fields);
        Assert.Equal(snapshot.Processes, decoded.Processes);
        Assert.Equal(SampleExtended(), decoded.Processes[0].Extended);
        Assert.Null(decoded.Processes[1].Extended);
        Assert.Equal(ProcessFields.GuiObjects, decoded.Processes[0].Unavailable);
    }

    [Fact]
    public void A_process_list_without_extended_values_from_an_older_collector_decodes()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime,
            [new ProcessInfo(4, 0, 1234, "System", null, null, "system", 1, 1, 2, 3, 4, double.NaN, 0, "cmd", ProcessFields.None,
                SampleExtended())]);
        var writer = new MessageWriter();
        writer.Start(MessageType.Processes);
        MessageCodec.Write(writer, snapshot);
        var full = writer.ToArray().AsSpan(IpcProtocol.HeaderBytes);
        // All three appended blocks: the extended values, the cumulative counters and the origins (ExtendedBytes
        // covers the extended record and its entries in the later blocks; the block counts and presence flags come on
        // top).
        var withoutExtended = full[..^(3 * (4 + 1) + ExtendedBytes(SampleExtended()))];

        var reader = new MessageReader(withoutExtended);
        var decoded = MessageCodec.ReadProcesses(ref reader);

        Assert.Null(decoded.Processes[0].Extended);
        Assert.Equal("cmd", decoded.Processes[0].CommandLine);
    }

    [Fact]
    public void A_process_list_without_cumulative_counters_from_an_older_collector_decodes_with_zero_totals()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime,
            [new ProcessInfo(4, 0, 1234, "System", null, null, "system", 1, 1, 2, 3, 4, double.NaN, 0, "cmd",
                ProcessFields.None, SampleExtended())]);
        var writer = new MessageWriter();
        writer.Start(MessageType.Processes);
        MessageCodec.Write(writer, snapshot);
        var full = writer.ToArray().AsSpan(IpcProtocol.HeaderBytes);
        var withoutTotals = full[..^(4 + TotalsEntryBytes + 4 + OriginsEntryBytes(SampleExtended()))];

        var reader = new MessageReader(withoutTotals);
        var decoded = MessageCodec.ReadProcesses(ref reader);

        Assert.Equal(SampleExtended() with
        {
            IoReadBytesTotal = 0, IoWriteBytesTotal = 0, IoOtherBytesTotal = 0, IoReadOperationsTotal = 0,
            IoWriteOperationsTotal = 0, IoOtherOperationsTotal = 0, PageFaultsTotal = 0,
            SessionUserName = null, Services = null,
        }, decoded.Processes[0].Extended);
    }

    [Fact]
    public void A_process_list_without_origins_from_an_older_collector_decodes_with_null_origins()
    {
        var snapshot = new ProcessSnapshot(Time, ProcessFields.CpuTime,
            [new ProcessInfo(4, 0, 1234, "svchost", null, null, "svchost", 1, 1, 2, 3, 4, double.NaN, 0, null,
                ProcessFields.None, SampleExtended())]);
        var full = Encode(snapshot);
        var withoutOrigins = full.AsSpan()[..^(4 + OriginsEntryBytes(SampleExtended()))];

        var reader = new MessageReader(withoutOrigins);
        var decoded = MessageCodec.ReadProcesses(ref reader);

        Assert.Equal(SampleExtended() with { SessionUserName = null, Services = null }, decoded.Processes[0].Extended);
    }

    [Fact]
    public void A_process_sent_without_extended_values_after_a_list_with_them_has_none()
    {
        // Regression: the decoder reuses its rows; a flag left over from the previous list revived its values.
        var decoder = new ProcessListDecoder();
        var with = new ProcessInfo(1, 0, 10, "a", null, null, "a", 0, 0, 0, 0, 0, 0, 0, null, ProcessFields.None,
            SampleExtended());
        Read(decoder, Encode(new ProcessSnapshot(Time, ProcessFields.CpuTime, [with])));

        var decoded = Read(decoder, Encode(new ProcessSnapshot(Time, ProcessFields.CpuTime, [with with { Extended = null }])));

        Assert.Null(decoded.Processes[0].Extended);

        static ProcessSnapshot Read(ProcessListDecoder decoder, byte[] payload)
        {
            var reader = new MessageReader(payload);
            return decoder.Read(ref reader);
        }
    }

    [Fact]
    public void The_process_decoder_reuses_unchanged_extended_records()
    {
        var processes = Enumerable.Range(0, 200).Select(static i => new ProcessInfo(100 + i, 4, 1000 + i, $"app{i}", null,
            null, $"app{i}", 0, 4096, 2048, 3, 10, 0, 0, null, ProcessFields.None, SampleExtended(i))).ToArray();
        var first = Encode(new ProcessSnapshot(Time, ProcessFields.CpuTime, processes));
        processes[7] = processes[7] with { Extended = SampleExtended(7) with { PrivateBytesDelta = 1 } };
        var second = Encode(new ProcessSnapshot(Time, ProcessFields.CpuTime, processes));
        var decoder = new ProcessListDecoder();

        var a = Read(decoder, first);
        var b = Read(decoder, second);

        Assert.Same(a.Processes[0], b.Processes[0]);
        Assert.Same(a.Processes[0].Extended, b.Processes[0].Extended);
        Assert.NotSame(a.Processes[7].Extended, b.Processes[7].Extended);
        Assert.Equal(1, b.Processes[7].Extended!.PrivateBytesDelta);
        Assert.Same(a.Processes[7].Extended!.Description, b.Processes[7].Extended!.Description);

        // Steady state: the list's array, the snapshot and the one changed process; no strings.
        Read(decoder, second);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Read(decoder, first);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 1, (200 * 8) + 1024);

        static ProcessSnapshot Read(ProcessListDecoder decoder, byte[] payload)
        {
            var reader = new MessageReader(payload);
            return decoder.Read(ref reader);
        }
    }

    [Fact]
    public void Connections_round_trip_with_every_endpoint_kind()
    {
        var connections = SampleConnections();
        var decoded = RoundTrip(MessageType.Connections, (IReadOnlyList<NetworkConnection>?)connections,
            MessageCodec.Write, static (ref MessageReader r) => MessageCodec.ReadConnections(ref r));
        Assert.Equal(connections, decoded!);
        Assert.Equal(3, ((NetworkConnection[])decoded!)[2].Local.Address.ScopeId);
        Assert.Null(RoundTrip(MessageType.Connections, (IReadOnlyList<NetworkConnection>?)null, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadConnections(ref r)));
    }

    [Fact]
    public void Network_activity_messages_round_trip()
    {
        var info = new NetworkActivityInfoMessage(true, [new HistoryTier(TimeSpan.FromSeconds(10), 720),
            new HistoryTier(TimeSpan.FromMinutes(2), 720)]);
        var decodedInfo = RoundTrip(MessageType.NetworkActivityInfo, info, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadNetworkActivityInfo(ref r));
        Assert.True(decodedInfo.MeasuresTraffic);
        Assert.Equal(info.Tiers, decodedInfo.Tiers);

        Assert.Equal(Time, RoundTrip(MessageType.NetworkApps, Time, MessageCodec.WriteTime,
            static (ref MessageReader r) => MessageCodec.ReadTime(ref r)));

        AppTraffic[] apps =
        [
            new("C:\\APPS\\BROWSER.EXE", "browser.exe", 1e9, 2e6, 12),
            new("system", "System", double.NaN, double.NaN, 0),
        ];
        Assert.Equal(apps, RoundTrip(MessageType.NetworkApps, (IReadOnlyList<AppTraffic>)apps, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadAppTraffic(ref r)));

        foreach (var request in new[] { new ConnectionLogRequest(Time, "C:\\APP.EXE"), new ConnectionLogRequest(Time, null) })
        {
            Assert.Equal(request, RoundTrip(MessageType.ConnectionLog, request, MessageCodec.Write,
                static (ref MessageReader r) => MessageCodec.ReadConnectionLogRequest(ref r)));
        }

        ConnectionLogEntry[] log =
        [
            new("C:\\APP.EXE", "app.exe", TransportProtocol.Tcp, "2001:db8::1", 443, Time.AddHours(-1), Time, true),
            new("system", "System", TransportProtocol.Udp, "10.0.0.1", 53, Time, Time, false),
        ];
        Assert.Equal(log, RoundTrip(MessageType.ConnectionLog, (IReadOnlyList<ConnectionLogEntry>)log, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadConnectionLog(ref r)));
    }

    [Fact]
    public void Traffic_ids_name_the_application_and_direction()
    {
        var id = MessageCodec.TrafficId("C:\\APPS\\X|Y.EXE", TrafficDirection.Send);
        Assert.True(MessageCodec.TryParseTrafficId(id, out var app, out var direction));
        Assert.Equal(("C:\\APPS\\X|Y.EXE", TrafficDirection.Send), (app, direction));
        Assert.True(MessageCodec.TryParseTrafficId(MessageCodec.TrafficId("system", TrafficDirection.Receive), out app,
            out direction));
        Assert.Equal(("system", TrafficDirection.Receive), (app, direction));
        Assert.False(MessageCodec.TryParseTrafficId("cpu/utilization", out _, out _));
        Assert.False(MessageCodec.TryParseTrafficId("rx|", out _, out _));
    }

    [Fact]
    public void Firewall_messages_round_trip()
    {
        foreach (var info in new FirewallInfo?[]
        {
            new("Windows Defender Firewall", true, true, false, ["Listing blocked connections needs HELM running as administrator."]),
            new("nftables", null, false, false, []),
            null,
        })
        {
            var decoded = RoundTrip(MessageType.Firewall, info, MessageCodec.Write,
                static (ref MessageReader r) => MessageCodec.ReadFirewall(ref r));
            Assert.Equal(info?.Name, decoded?.Name);
            Assert.Equal(info?.Enabled, decoded?.Enabled);
            Assert.Equal(info?.Notes, decoded?.Notes);
        }

        FirewallRule[] rules =
        [
            new("{1234}", "HELM: block game.exe", true, FirewallDirection.Outbound, FirewallAction.Block, "C:\\game.exe",
                "Any", null, null, true),
            new("inet filter input 12", "ssh", false, FirewallDirection.Inbound, FirewallAction.Allow, null, "TCP", "22",
                "10.0.0.0/8", false),
        ];
        Assert.Equal(rules, RoundTrip(MessageType.FirewallRules, (IReadOnlyList<FirewallRule>?)rules, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadFirewallRules(ref r))!);
        Assert.Null(RoundTrip(MessageType.FirewallRules, (IReadOnlyList<FirewallRule>?)null, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadFirewallRules(ref r)));

        BlockedConnection[] blocked =
        [
            new(Time, FirewallDirection.Inbound, TransportProtocol.Udp, new IPEndPoint(IPAddress.Any, 137),
                new IPEndPoint(IPAddress.Parse("192.168.1.20"), 137), 4, "System"),
            new(Time, FirewallDirection.Outbound, TransportProtocol.Tcp, null, null, 0, null),
        ];
        Assert.Equal(blocked, RoundTrip(MessageType.BlockedConnections, (IReadOnlyList<BlockedConnection>?)blocked,
            MessageCodec.Write, static (ref MessageReader r) => MessageCodec.ReadBlockedConnections(ref r))!);

        var block = new BlockProgramRequest("C:\\Games\\game.exe", FirewallDirection.Outbound);
        Assert.Equal(block, RoundTrip(MessageType.BlockProgram, block, MessageCodec.Write,
            static (ref MessageReader r) => MessageCodec.ReadBlockProgram(ref r)));
        Assert.Equal("{1234}", RoundTrip(MessageType.RemoveFirewallRule, "{1234}", MessageCodec.WriteId,
            static (ref MessageReader r) => MessageCodec.ReadId(ref r)));
    }

    [Fact]
    public void Invalid_values_are_protocol_errors()
    {
        // An address of 5 bytes, an undefined protocol, a port out of range: malformed, not an exception of another kind.
        AssertMalformed(w =>
        {
            w.WriteBool(true);
            w.WriteCount(1);
            w.WriteByte((byte)TransportProtocol.Tcp);
            w.WriteByte(5);
        }, static (ref MessageReader r) => MessageCodec.ReadConnections(ref r));
        AssertMalformed(w =>
        {
            w.WriteBool(true);
            w.WriteCount(1);
            w.WriteByte(9);
        }, static (ref MessageReader r) => MessageCodec.ReadConnections(ref r));
        AssertMalformed(w =>
        {
            w.WriteBool(true);
            w.WriteCount(1);
            w.WriteByte((byte)TransportProtocol.Tcp);
            w.WriteByte(4);
            w.WriteUInt32(0x0100007F);
            w.WriteInt32(70_000);
        }, static (ref MessageReader r) => MessageCodec.ReadConnections(ref r));
        AssertMalformed(w =>
        {
            w.WriteTime(Time);
            w.WriteString(" ");
        }, static (ref MessageReader r) => MessageCodec.ReadConnectionLogRequest(ref r));
        AssertMalformed(w =>
        {
            w.WriteString("C:\\x.exe");
            w.WriteByte(7);
        }, static (ref MessageReader r) => MessageCodec.ReadBlockProgram(ref r));
        AssertMalformed(w =>
        {
            w.WriteBool(true);
            w.WriteString("fw");
            w.WriteByte(3);
        }, static (ref MessageReader r) => MessageCodec.ReadFirewall(ref r));
    }

    private static void AssertMalformed<T>(Action<MessageWriter> write, PayloadDecoder<T> read)
    {
        var writer = new MessageWriter();
        writer.Start(MessageType.Connections);
        write(writer);
        var bytes = writer.ToArray()[IpcProtocol.HeaderBytes..];
        Assert.Throws<ProtocolException>(() =>
        {
            var reader = new MessageReader(bytes);
            read(ref reader);
        });
    }

    private static byte[] Encode(ProcessSnapshot snapshot)
    {
        var writer = new MessageWriter();
        writer.Start(MessageType.Processes);
        MessageCodec.Write(writer, snapshot);
        return writer.ToArray()[IpcProtocol.HeaderBytes..];
    }

    /// <summary>Encoded size of one process's extended values (after its presence flag).</summary>
    private static int ExtendedBytes(ProcessExtendedInfo extended)
    {
        var with = Encode(new ProcessSnapshot(Time, ProcessFields.None,
            [new ProcessInfo(1, 0, 1, "a", null, null, "a", 0, 0, 0, 0, 0, 0, 0, null, ProcessFields.None, extended)]));
        var without = Encode(new ProcessSnapshot(Time, ProcessFields.None,
            [new ProcessInfo(1, 0, 1, "a", null, null, "a", 0, 0, 0, 0, 0, 0, 0)]));
        return with.Length - without.Length;
    }

    internal static SensorId TrafficSensor(string app, TrafficDirection direction) =>
        new(MessageCodec.TrafficId(app, direction));
}
