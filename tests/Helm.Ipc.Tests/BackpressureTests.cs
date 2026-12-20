using System.Diagnostics;
using System.Net.Sockets;
using Helm.Ipc.Client;
using Helm.Ipc.Protocol;
using Helm.Ipc.Server;

namespace Helm.Ipc.Tests;

/// <summary>A client that stops reading never slows the sampling side, and cannot make the collector hoard memory.</summary>
public sealed class BackpressureTests
{
    private static Socket ConnectSilentClient(string socketPath)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        {
            ReceiveBufferSize = 4096,
        };
        socket.Connect(new UnixDomainSocketEndPoint(socketPath));
        var writer = new MessageWriter();
        writer.Start(MessageType.Hello);
        MessageCodec.Write(writer, new HelloMessage(1, 1, "silent", HelloOptions.SubscribeProcesses));
        socket.Send(writer.ToArray());
        return socket;
    }

    [Fact]
    public void A_client_that_never_reads_skips_frames_and_never_blocks_sampling()
    {
        using var dir = new TempDirectory();
        var socketPath = dir.File("c.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow), withHistory: false);
        session.Run(1, TimeSpan.FromSeconds(1));
        using var server = new CollectorServer(session, new CollectorServerOptions { SocketPath = socketPath });
        server.Start();
        using var silent = ConnectSilentClient(socketPath);
        using var reader = RemoteSession.Connect(new RemoteSessionOptions { SocketPath = socketPath, Reconnect = false });
        Wait.Until(() => server.ClientCount == 2, "both clients");

        // Thousands of ticks while one client reads nothing: each tick only sets a flag for the dispatcher.
        var watch = Stopwatch.StartNew();
        var slowest = TimeSpan.Zero;
        for (var i = 0; i < 5000; i++)
        {
            var tick = Stopwatch.StartNew();
            session.Provider.Set(TestProvider.Total, i % 100);
            session.Run(1, TimeSpan.FromSeconds(1));
            slowest = tick.Elapsed > slowest ? tick.Elapsed : slowest;
        }

        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"5000 ticks took {watch.Elapsed}");
        Assert.True(slowest < TimeSpan.FromSeconds(1), $"slowest tick {slowest}");

        // The reading client is current; the silent one is still connected and only ever holds the newest frame.
        session.Provider.Set(TestProvider.Total, 1234);
        session.Run(1, TimeSpan.FromSeconds(1));
        Wait.Until(() => reader.Latest.Get(TestProvider.Total).Raw == 1234, "the reading client to stay current");
        Assert.Equal(2, server.ClientCount);
    }

    [Fact]
    public void A_client_too_far_behind_on_ordered_messages_is_disconnected()
    {
        using var dir = new TempDirectory();
        var socketPath = dir.File("c.sock");
        using var session = new TestSession(new ManualClock(DateTimeOffset.UtcNow), withHistory: false);
        session.Run(1, TimeSpan.FromSeconds(1));
        var logs = new List<string>();
        using var server = new CollectorServer(session, new CollectorServerOptions
        {
            SocketPath = socketPath,
            MaxQueuedBytesPerClient = 64 * 1024,
            Log = line =>
            {
                lock (logs)
                {
                    logs.Add(line);
                }
            },
        });
        server.Start();
        using var silent = ConnectSilentClient(socketPath);
        Wait.Until(() => server.ClientCount == 1, "the silent client");

        // Settings pushes are ordered (never dropped): they pile up until the limit, then the client is dropped.
        // Changes made faster than the dispatcher wakes up merge into one push (on a loaded machine 2000 changes
        // could be a handful of pushes), so keep changing, with room for the dispatcher, until the client is gone.
        var settings = session.Settings;
        var deadline = Stopwatch.StartNew();
        for (var i = 0; server.ClientCount > 0 && deadline.Elapsed < TimeSpan.FromSeconds(30); i++)
        {
            settings.Display.TimeAxisKneeSeconds = 10 + (i % 50);
            session.ApplySettings(settings);
            if (i % 8 == 7)
            {
                Thread.Sleep(1);
            }
        }

        Wait.Until(() => server.ClientCount == 0, "the slow client to be disconnected");
        lock (logs)
        {
            Assert.Contains(logs, l => l.Contains("too far behind", StringComparison.Ordinal));
        }
    }
}

/// <summary>The per-client queue: ordered messages first and never dropped, frames latest-wins, a byte limit.</summary>
public sealed class SendQueueTests
{
    [Fact]
    public async Task Frames_are_replaced_and_ordered_messages_go_first()
    {
        using var queue = new SendQueue(1024);
        queue.SetFrame([1]);
        queue.SetFrame([2]);
        queue.SetProcesses([7]);
        queue.SetProcesses([8]);
        Assert.True(queue.EnqueueOrdered([10]));
        Assert.True(queue.EnqueueOrdered([11]));

        Assert.Equal([10], await queue.TakeAsync(CancellationToken.None));
        Assert.Equal([11], await queue.TakeAsync(CancellationToken.None));
        Assert.Equal([2], await queue.TakeAsync(CancellationToken.None));
        Assert.Equal([8], await queue.TakeAsync(CancellationToken.None));
        Assert.Equal(1, queue.DroppedFrames);

        var pending = queue.TakeAsync(CancellationToken.None).AsTask();
        Assert.False(pending.IsCompleted);
        queue.SetFrame([3]);
        Assert.Equal([3], await pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Ordered_messages_beyond_the_limit_are_refused_and_close_ends_the_writer()
    {
        using var queue = new SendQueue(100);
        Assert.True(queue.EnqueueOrdered(new byte[60]));
        Assert.False(queue.EnqueueOrdered(new byte[60]));
        Assert.NotNull(await queue.TakeAsync(CancellationToken.None));
        Assert.True(queue.EnqueueOrdered(new byte[60]));

        queue.Close();
        Assert.Null(await queue.TakeAsync(CancellationToken.None));
        Assert.False(queue.EnqueueOrdered([1]));
    }
}
