using System.Net.Sockets;
using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Ipc.Client;
using Helm.Ipc.Protocol;
using Helm.Ipc.Server;
using Helm.Runtime;

namespace Helm.Ipc.Tests;

/// <summary>
/// Random, truncated and bit-flipped payloads: decoders throw <see cref="ProtocolException"/> or succeed, nothing
/// else; and a collector fed garbage over the socket only drops that connection.
/// </summary>
public sealed class FuzzTests
{
    private delegate void Decode(ReadOnlySpan<byte> payload);

    private static readonly DateTimeOffset Time = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private static Decode D<T>(PayloadDecoder<T> decoder) => payload =>
    {
        var reader = new MessageReader(payload);
        decoder(ref reader);
    };

    private static readonly (string Name, Decode Decode)[] Decoders =
    [
        ("hello", D(static (ref MessageReader r) => MessageCodec.ReadHello(ref r))),
        ("welcome", D(static (ref MessageReader r) => MessageCodec.ReadWelcome(ref r))),
        ("error", D(static (ref MessageReader r) => MessageCodec.ReadError(ref r))),
        ("catalog", D(static (ref MessageReader r) => MessageCodec.ReadCatalog(ref r))),
        ("frame", D(static (ref MessageReader r) => MessageCodec.ReadFrame(ref r))),
        ("processes", D(static (ref MessageReader r) => MessageCodec.ReadProcesses(ref r))),
        ("settings", D(static (ref MessageReader r) => MessageCodec.ReadSettings(ref r))),
        ("modules", D(static (ref MessageReader r) => MessageCodec.ReadModules(ref r))),
        ("alerts", D(static (ref MessageReader r) => MessageCodec.ReadAlerts(ref r))),
        ("history request", D(static (ref MessageReader r) => MessageCodec.ReadHistoryRequest(ref r))),
        ("history results", D(static (ref MessageReader r) => MessageCodec.ReadHistoryResults(ref r))),
        ("history range", D(static (ref MessageReader r) => MessageCodec.ReadHistoryRange(ref r))),
        ("sensor", D(static (ref MessageReader r) => MessageCodec.ReadSensor(ref r))),
        ("process top request", D(static (ref MessageReader r) => MessageCodec.ReadProcessTopRequest(ref r))),
        ("process top", D(static (ref MessageReader r) => MessageCodec.ReadProcessTop(ref r))),
        ("process history", D(static (ref MessageReader r) => MessageCodec.ReadProcessHistoryRequest(ref r))),
        ("statuses", D(static (ref MessageReader r) => MessageCodec.ReadProviderStatuses(ref r))),
        ("statistics", D(static (ref MessageReader r) => MessageCodec.ReadStatistics(ref r))),
        ("usage", D(static (ref MessageReader r) => MessageCodec.ReadResourceUsage(ref r))),
        ("module switches", D(static (ref MessageReader r) => MessageCodec.ReadModuleSwitches(ref r))),
        ("module result", D(static (ref MessageReader r) => MessageCodec.ReadModuleApplyResult(ref r))),
        ("settings result", D(static (ref MessageReader r) => MessageCodec.ReadSettingsApplyResult(ref r))),
        ("process action", D(static (ref MessageReader r) => MessageCodec.ReadProcessAction(ref r))),
        ("process result", D(static (ref MessageReader r) => MessageCodec.ReadProcessActionResult(ref r))),
        ("sensor request", D(static (ref MessageReader r) => MessageCodec.ReadSensorRequest(ref r))),
        ("points", D(static (ref MessageReader r) => MessageCodec.ReadPoints(ref r))),
        ("incidents", D(static (ref MessageReader r) => MessageCodec.ReadIncidents(ref r))),
        ("incident", D(static (ref MessageReader r) => MessageCodec.ReadOptionalIncident(ref r))),
        ("services", D(static (ref MessageReader r) => MessageCodec.ReadServices(ref r))),
        ("startup items", D(static (ref MessageReader r) => MessageCodec.ReadStartupItems(ref r))),
        ("user sessions", D(static (ref MessageReader r) => MessageCodec.ReadUserSessions(ref r))),
        ("service control", D(static (ref MessageReader r) => MessageCodec.ReadServiceControl(ref r))),
        ("connections", D(static (ref MessageReader r) => MessageCodec.ReadConnections(ref r))),
        ("network info", D(static (ref MessageReader r) => MessageCodec.ReadNetworkActivityInfo(ref r))),
        ("time", D(static (ref MessageReader r) => MessageCodec.ReadTime(ref r))),
        ("app traffic", D(static (ref MessageReader r) => MessageCodec.ReadAppTraffic(ref r))),
        ("connection log request", D(static (ref MessageReader r) => MessageCodec.ReadConnectionLogRequest(ref r))),
        ("connection log", D(static (ref MessageReader r) => MessageCodec.ReadConnectionLog(ref r))),
        ("firewall", D(static (ref MessageReader r) => MessageCodec.ReadFirewall(ref r))),
        ("firewall rules", D(static (ref MessageReader r) => MessageCodec.ReadFirewallRules(ref r))),
        ("blocked", D(static (ref MessageReader r) => MessageCodec.ReadBlockedConnections(ref r))),
        ("block program", D(static (ref MessageReader r) => MessageCodec.ReadBlockProgram(ref r))),
        ("id", D(static (ref MessageReader r) => MessageCodec.ReadId(ref r))),
    ];

    /// <summary>Valid payloads of many message kinds, the seeds for truncation and bit flips.</summary>
    private static List<byte[]> Seeds()
    {
        using var session = new TestSession(new ManualClock(Time));
        session.Run(3, TimeSpan.FromSeconds(1));
        var writer = new MessageWriter();
        var seeds = new List<byte[]>();
        void Add(Action<MessageWriter> write)
        {
            writer.Start(MessageType.Frame);
            write(writer);
            seeds.Add(writer.ToArray()[IpcProtocol.HeaderBytes..]);
        }

        Add(w => MessageCodec.Write(w, new HelloMessage(1, 1, "fuzz", HelloOptions.SubscribeProcesses)));
        Add(w => MessageCodec.Write(w, new WelcomeMessage(1, false, "child", 1, "linux",
            new RemoteHostInfo("h", "o", "v", Time), TestSession.Tiers, true, true)));
        Add(w => MessageCodec.Write(w, session.Latest.Catalog));
        Add(w => MessageCodec.WriteFrame(w, 1, 2, Time, session.Latest.Values));
        Add(w => MessageCodec.Write(w, new ProcessSnapshot(Time, ProcessFields.CpuTime,
            [new ProcessInfo(1, 0, 2, "a", "/bin/a", "root", "/bin/a", 1, 2, 3, 4, 5, 6, 7)])));
        Add(w => MessageCodec.Write(w, session.Modules));
        Add(w => MessageCodec.Write(w, new AlertsMessage(new AlertEvent("r", "R", TestProvider.Total, 1, Time, Time), [])));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<HistoryReadEntry>)[new HistoryReadEntry(TestProvider.Total, Time, Time, TimeSpan.FromSeconds(1), 10)]));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<HistoryReadResult>)[new HistoryReadResult(true, [new HistoryPoint(Time, 1, 2, 3)])]));
        Add(w => MessageCodec.Write(w, session.GetProviderStatuses()));
        Add(w => MessageCodec.Write(w, session.GetStatistics()));
        Add(w => MessageCodec.Write(w, new ProcessHistoryReadRequest("g", ProcessMetric.Cpu, Time, Time, TimeSpan.FromSeconds(1), 5)));
        Add(w => MessageCodec.Write(w, (IReadOnlyDictionary<string, bool>)new Dictionary<string, bool> { ["a"] = true }));
        Add(w => MessageCodec.Write(w, new SensorRequestMessage(3, TestProvider.OnDemand)));
        Add(w => MessageCodec.Write(w, new ProcessSnapshot(Time, ProcessFields.CpuTime,
            [new ProcessInfo(1, 0, 2, "a", "/bin/a", "root", "/bin/a", 1, 2, 3, 4, 5, 6, 7, "/bin/a -x")])));
        Add(w => MessageCodec.Write(w, new AlertsMessage(
            new AlertEvent("r", "R", TestProvider.Total, 1, Time, null, Runtime.Settings.AlertSeverity.Critical), [])));
        Add(w => MessageCodec.Write(w, new IncidentsMessage(CodecExtensionTests.SampleIncident(), [CodecExtensionTests.SampleIncident(1)])));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.SystemInfo.ServiceInfo>)[new Core.SystemInfo.ServiceInfo("a", "A", "d",
            Core.SystemInfo.ServiceState.Running, Core.SystemInfo.ServiceStartMode.Manual, 4, "x", "/a")]));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.SystemInfo.StartupItem>)[new Core.SystemInfo.StartupItem("a", "b", "c",
            Core.SystemInfo.StartupScope.User, true)]));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.SystemInfo.UserSession>)[new Core.SystemInfo.UserSession("a", "b", 1,
            "Active", "tty1", Time)]));
        Add(w => MessageCodec.Write(w, new WelcomeMessage(1, false, "child", 1, "linux", null, TestSession.Tiers, true, true,
            CollectorCapabilities.Restart)));
        Add(w => MessageCodec.Write(w, new ProcessSnapshot(Time, ProcessFields.Gpu | ProcessFields.Network,
            [new ProcessInfo(1, 0, 2, "a", "/bin/a", "root", "/bin/a", 1, 2, 3, 4, 5, 6, 7, "/bin/a -x", ProcessFields.Gpu,
                NetworkCodecTests.SampleExtended())])));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.Network.NetworkConnection>?)NetworkCodecTests.SampleConnections()));
        Add(w => MessageCodec.Write(w, new NetworkActivityInfoMessage(true, TestSession.Tiers)));
        Add(w => MessageCodec.WriteTime(w, Time));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.Network.AppTraffic>)[new Core.Network.AppTraffic("k", "n", 1, double.NaN, 3)]));
        Add(w => MessageCodec.Write(w, new ConnectionLogRequest(Time, "k")));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.Network.ConnectionLogEntry>)[new Core.Network.ConnectionLogEntry("k", "n",
            Core.Network.TransportProtocol.Udp, "::1", 53, Time, Time, true)]));
        Add(w => MessageCodec.Write(w, new Core.Network.FirewallInfo("fw", true, true, false, ["note"])));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.Network.FirewallRule>?)[new Core.Network.FirewallRule("id", "n", true,
            Core.Network.FirewallDirection.Inbound, Core.Network.FirewallAction.Block, "/bin/a", "TCP", "22", null, true)]));
        Add(w => MessageCodec.Write(w, (IReadOnlyList<Core.Network.BlockedConnection>?)[new Core.Network.BlockedConnection(Time,
            Core.Network.FirewallDirection.Inbound, Core.Network.TransportProtocol.Tcp,
            new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Loopback, 80), null, 4, "x")]));
        Add(w => MessageCodec.Write(w, new BlockProgramRequest("/bin/a", Core.Network.FirewallDirection.Outbound)));
        Add(w => MessageCodec.WriteId(w, "rule-1"));
        return seeds;
    }

    private static void AssertOnlyProtocolErrors(ReadOnlySpan<byte> payload, string context)
    {
        foreach (var (name, decode) in Decoders)
        {
            try
            {
                decode(payload);
            }
            catch (ProtocolException)
            {
            }
#pragma warning disable CA1031 // The point of the test: report any other exception.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Assert.Fail($"{name} decoder threw {ex.GetType().Name} on {context}: {ex.Message}");
            }
        }
    }

    [Fact]
    public void Random_bytes_only_raise_protocol_errors()
    {
        var random = new Random(1234);
        for (var i = 0; i < 3000; i++)
        {
            var bytes = new byte[random.Next(0, 300)];
            random.NextBytes(bytes);
            // Bias some inputs towards plausible small counts and lengths, which reach deeper into the decoders.
            if (i % 3 == 0)
            {
                for (var j = 0; j + 4 <= bytes.Length; j += random.Next(4, 16))
                {
                    BitConverter.TryWriteBytes(bytes.AsSpan(j), random.Next(-2, 8));
                }
            }

            AssertOnlyProtocolErrors(bytes, $"random input {i}");
        }
    }

    [Fact]
    public void Truncated_and_bit_flipped_messages_only_raise_protocol_errors()
    {
        var random = new Random(99);
        foreach (var seed in Seeds())
        {
            for (var length = 0; length < seed.Length; length++)
            {
                AssertOnlyProtocolErrors(seed.AsSpan(0, length), $"prefix of {length}/{seed.Length}");
            }

            for (var i = 0; i < 300; i++)
            {
                var copy = (byte[])seed.Clone();
                var flips = random.Next(1, 4);
                for (var f = 0; f < flips && copy.Length > 0; f++)
                {
                    copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                }

                AssertOnlyProtocolErrors(copy, "bit flip");
            }
        }
    }

    [Fact]
    public void Garbage_on_the_socket_drops_that_connection_and_the_collector_keeps_serving()
    {
        using var dir = new TempDirectory();
        var socketPath = dir.File("c.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow));
        session.Provider.Set(TestProvider.Total, 33);
        session.Run(1, TimeSpan.FromSeconds(1));
        var logs = new List<string>();
        using var server = new CollectorServer(session, new CollectorServerOptions
        {
            SocketPath = socketPath,
            HandshakeTimeout = TimeSpan.FromMilliseconds(500),
            Log = line =>
            {
                lock (logs)
                {
                    logs.Add(line);
                }
            },
        });
        server.Start();

        var random = new Random(7);
        for (var i = 0; i < 40; i++)
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            byte[] bytes;
            if (i % 4 == 0)
            {
                // A huge length: must be rejected without allocating it.
                bytes = [0xFF, 0xFF, 0xFF, 0x7F, 1, 0, 1, 0, 0, 0];
            }
            else if (i % 4 == 1)
            {
                // A valid hello followed by garbage frames.
                var writer = new MessageWriter();
                writer.Start(MessageType.Hello);
                MessageCodec.Write(writer, new HelloMessage(1, 1, "fuzz", HelloOptions.None));
                var garbage = new byte[random.Next(10, 200)];
                random.NextBytes(garbage);
                BitConverter.TryWriteBytes(garbage, garbage.Length - 4);
                bytes = [.. writer.ToArray(), .. garbage];
            }
            else
            {
                bytes = new byte[random.Next(1, 100)];
                random.NextBytes(bytes);
            }

            try
            {
                socket.Send(bytes);
                socket.Shutdown(SocketShutdown.Send);
                // Drain until the collector hangs up.
                var buffer = new byte[4096];
                socket.ReceiveTimeout = 3000;
                while (socket.Receive(buffer) > 0)
                {
                }
            }
            catch (SocketException)
            {
                // The collector closed first: fine.
            }
        }

        // The collector still serves a real client.
        using var client = RemoteSession.Connect(new RemoteSessionOptions { SocketPath = socketPath, Reconnect = false });
        Wait.Until(() => client.Latest.Get(TestProvider.Total).Raw == 33, "a value after the garbage");
        Wait.Until(() => server.ClientCount == 1, "only the real client left connected");
    }
}
