using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Ipc.Client;
using Helm.Ipc.Protocol;
using Helm.Ipc.Server;

namespace Helm.Ipc.Tests;

/// <summary>History reads with valid but very large tiers stay within the protocol's limits.</summary>
public sealed class HistoryLimitTests : IDisposable
{
    // Valid settings (each tier at most 1,000,000 buckets): 1 day of seconds, 60 days of 10 s, a year of minutes.
    private static readonly HistoryTier[] LargeTiers =
    [
        new(TimeSpan.FromSeconds(1), 86_400),
        new(TimeSpan.FromSeconds(10), 518_400),
        new(TimeSpan.FromSeconds(60), 525_600),
    ];

    private readonly TempDirectory _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero));
    private readonly TestSession _session;
    private readonly List<IDisposable> _owned = [];

    public HistoryLimitTests() => _session = new TestSession(_clock);

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _session.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void A_first_fetch_of_large_tiers_is_split_into_chunks_that_cover_every_bucket()
    {
        var sensor = new RemoteHistory.SensorHistory(new SensorId("cpu/utilization"), LargeTiers.Length);
        var now = HistorySegments.ToEpochTicks(_clock.GetUtcNow());

        for (var t = 0; t < LargeTiers.Length; t++)
        {
            var whole = sensor.UpdateEntry(LargeTiers, t, now);
            var chunks = new List<HistoryReadEntry>();
            sensor.AddEntries(LargeTiers, t, now, chunks);

            Assert.All(chunks, static c => Assert.InRange(c.MaxPoints, 1, RemoteHistory.ChunkPoints + 4));
            Assert.Equal(whole.Oldest, chunks[0].Oldest);
            Assert.Equal(whole.Newest, chunks[^1].Newest);
            var resolution = LargeTiers[t].Resolution;
            for (var i = 1; i < chunks.Count; i++)
            {
                // Adjacent: the next chunk starts with the bucket after the previous chunk's last.
                Assert.Equal(chunks[i - 1].Newest + resolution, chunks[i].Oldest);
            }
        }
    }

    [Fact]
    public void A_history_request_over_the_limit_is_refused_and_the_connection_stays()
    {
        var path = _dir.File("c.sock");
        var server = new CollectorServer(_session, new CollectorServerOptions { SocketPath = path, Role = "child" });
        server.Start();
        _owned.Add(server);
        var client = RemoteSession.Connect(new RemoteSessionOptions { SocketPath = path, TimeProvider = _clock });
        _owned.Add(client);
        var now = _clock.GetUtcNow();
        HistoryReadEntry[] entries =
        [
            new(TestProvider.Total, now.AddDays(-1), now, TimeSpan.FromSeconds(1), 400_000),
            new(TestProvider.Total, now.AddDays(-60), now, TimeSpan.FromSeconds(10), 400_000),
            new(TestProvider.Total, now.AddDays(-365), now, TimeSpan.FromSeconds(60), 400_000),
        ];

        var answered = client.TryCall(MessageType.HistoryRead, w => MessageCodec.Write(w, entries),
            static (ref MessageReader r) => MessageCodec.ReadHistoryResults(ref r), out _, out var error,
            TimeSpan.FromSeconds(5));

        Assert.False(answered);
        Assert.Contains("at most", error, StringComparison.Ordinal);
        Assert.True(client.IsConnected);
        Assert.Equal(1, server.ClientCount);
    }
}
