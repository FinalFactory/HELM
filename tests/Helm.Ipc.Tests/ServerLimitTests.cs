using System.Buffers.Binary;
using System.Net.Sockets;
using Helm.Core.Processes;
using Helm.Ipc.Client;
using Helm.Ipc.Protocol;
using Helm.Ipc.Server;

namespace Helm.Ipc.Tests;

/// <summary>
/// What the collector spends without clients, and what one client may make it spend or record. Not run in parallel
/// with other tests: one test measures the process's allocations.
/// </summary>
[Collection(SerialTests.Name)]
public sealed class ServerLimitTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly TestSession _session;
    private readonly List<IDisposable> _owned = [];

    public ServerLimitTests()
    {
        _session = new TestSession(_clock);
        _session.Provider.Set(TestProvider.Total, 12.5);
    }

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _session.Dispose();
        _dir.Dispose();
    }

    private string SocketPath => _dir.File("c.sock");

    private CollectorServer StartServer(bool systemWide = false, bool acceptChanges = true)
    {
        var server = new CollectorServer(_session, new CollectorServerOptions
        {
            SocketPath = SocketPath,
            Role = systemWide ? "service" : "child",
            SystemWide = systemWide,
            AcceptChanges = acceptChanges,
        });
        server.Start();
        _owned.Add(server);
        return server;
    }

    private RemoteSession Connect(bool subscribeProcesses = true)
    {
        var client = RemoteSession.Connect(new RemoteSessionOptions
        {
            SocketPath = SocketPath,
            Reconnect = false,
            TimeProvider = _clock,
            CallTimeout = TimeSpan.FromSeconds(5),
            SubscribeProcesses = subscribeProcesses,
        });
        _owned.Add(client);
        return client;
    }

    private static ProcessSnapshot Processes(DateTimeOffset time) => new(time, ProcessFields.CpuTime,
        [new ProcessInfo(4, 0, 1, "System", null, null, "system", 1, 2, 3, 4, 5, double.NaN, double.NaN, "cmd")]);

    /// <summary>Waits until the dispatcher has handled everything signalled so far (no new round for 100 ms).</summary>
    private static void Settle(CollectorServer server)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        var dispatches = server.Dispatches;
        do
        {
            Thread.Sleep(100);
            var now = server.Dispatches;
            if (now == dispatches)
            {
                return;
            }

            dispatches = now;
        }
        while (DateTime.UtcNow < deadline);
    }

    [Fact]
    public void Nothing_is_encoded_while_no_client_listens_and_a_new_client_still_gets_the_latest_state()
    {
        var server = StartServer();
        Settle(server);
        for (var i = 0; i < 20; i++)
        {
            _session.Run(1, TimeSpan.FromSeconds(1));
            _session.SetProcesses(Processes(_clock.GetUtcNow()));
        }

        Settle(server);
        Assert.Equal(0, server.EncodedFrames);
        Assert.Equal(0, server.EncodedProcessLists);

        var client = Connect();
        Wait.Until(() => client.Latest.Get(TestProvider.Total).TryGet(out var v) && v == 12.5, "the latest values");
        Wait.Until(() => client.Processes.Processes.Count == 1, "the latest process list");
        Assert.Equal(1, server.EncodedFrames);
        Assert.Equal(1, server.EncodedProcessLists);
    }

    [Fact]
    public void Process_lists_are_only_encoded_for_a_client_that_subscribes()
    {
        var server = StartServer();
        var client = Connect(subscribeProcesses: false);
        Assert.True(client.IsConnected);
        for (var i = 0; i < 5; i++)
        {
            _session.SetProcesses(Processes(_clock.GetUtcNow()));
            Settle(server);
        }

        Assert.Equal(0, server.EncodedProcessLists);
    }

    [Fact]
    public void Connections_that_announce_huge_frames_and_never_send_them_cost_the_collector_almost_nothing()
    {
        var server = StartServer();
        var header = new byte[IpcProtocol.HeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)IpcProtocol.MaxClientMessageBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), (ushort)MessageType.Hello);
        var sockets = new List<Socket>();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        try
        {
            for (var i = 0; i < 40; i++)
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                sockets.Add(socket);
                try
                {
                    socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
                    socket.Send(header);
                    socket.Send([1]);
                }
                catch (SocketException)
                {
                    // Closed by the collector (too many in their handshake) or the backlog was full: both fine.
                }
            }

            Thread.Sleep(500);
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            // Before: every connection allocated its announced 4 MiB at once (40 × 4 MiB = 160 MiB).
            Assert.True(allocated < 32L << 20, $"{allocated / (1 << 20)} MiB allocated for 40 idle connections");
            Assert.InRange(server.PendingHandshakes, 0, 16);
        }
        finally
        {
            foreach (var socket in sockets)
            {
                socket.Dispose();
            }
        }

        // Real clients still get in.
        Wait.Until(() => server.PendingHandshakes == 0, "the idle connections to be closed");
        Assert.True(Connect().IsConnected);
    }

    [Fact]
    public void A_read_only_client_of_a_system_collector_cannot_flood_incidents()
    {
        StartServer(systemWide: true, acceptChanges: false);
        var client = Connect();

        Assert.NotNull(client.MarkSlowNow());
        // Right after: refused (one per 10 s and connection).
        Assert.Null(client.MarkSlowNow());
        Assert.Single(_session.Incidents);
    }

    [Fact]
    public void A_user_collector_does_not_limit_its_own_users_marks()
    {
        StartServer();
        var client = Connect();

        for (var i = 0; i < 5; i++)
        {
            Assert.NotNull(client.MarkSlowNow());
        }
    }

    [Fact]
    public void Services_of_a_system_collector_are_controlled_only_by_an_administrator()
    {
        _session.ServiceControl = true;
        StartServer(systemWide: true, acceptChanges: true);
        var client = Connect();

        // The test process is the client: elevated (or root) or not decides.
        var administrator = Environment.IsPrivilegedProcess;
        Assert.Equal(administrator, client.CanControlServices);
        var ok = client.TryControlService("spooler", start: false, out var failure);
        Assert.Equal(administrator, ok);
        if (!administrator)
        {
            Assert.Contains("only an elevated administrator", failure, StringComparison.Ordinal);
            Assert.Empty(_session.ServiceCalls);
        }
    }

    [Fact]
    public void Services_of_a_user_collector_stay_controllable_by_its_user()
    {
        _session.ServiceControl = true;
        StartServer();
        var client = Connect();

        Assert.True(client.CanControlServices);
        Assert.True(client.TryControlService("spooler", start: true, out _));
        Assert.Equal(["start spooler"], _session.ServiceCalls);
    }
}

/// <summary>Tests that measure process-wide numbers (allocations) and must not run alongside others.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialTests
{
    public const string Name = "Serial (process-wide measurements)";
}
