using System.Diagnostics;
using Helm.App.DesignData;
using Helm.App.ViewModels;
using Helm.Ipc.Client;
using Helm.Ipc.Server;

namespace Helm.App.Tests.Shell;

/// <summary>
/// The title bar's sampling state and the status bar's sources: "live" only while fresh samples arrive from a
/// connected collector (review finding: a disconnected collector kept "live · 1 s" green).
/// </summary>
public sealed class StatusLivenessTests
{
    private sealed class NoTimer : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private static MainViewModel Shell(Runtime.IHelmSession session, TimeProvider time) =>
        new(session, TestData.Inline, new TestRestart().Restart, static (_, _) => new NoTimer(), null, TestData.Inline,
            time);

    [Fact]
    public void Samples_that_stop_arriving_turn_the_state_from_live_to_stalled_and_back()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session, session.Time);
        session.Advance(1);
        Assert.True(shell.IsLive);
        Assert.Equal("live · 1 s", shell.SamplingState);
        Assert.False(shell.HasSamplingProblem);

        // No sample for a while: the watchdog timer notices without any event from the session.
        session.Time.Advance(TimeSpan.FromSeconds(6));

        Assert.False(shell.IsLive);
        Assert.True(shell.HasSamplingProblem);
        Assert.StartsWith("no new samples", shell.SamplingState, StringComparison.Ordinal);
        Assert.False(shell.SourcesHealthy);

        session.Advance(1);
        Assert.True(shell.IsLive);
        Assert.False(shell.HasSamplingProblem);
    }

    [Fact]
    public void A_minimized_window_does_not_count_slow_background_samples_as_stalled()
    {
        using var session = new RecordingSession();
        using var shell = Shell(session, session.Time);
        session.Advance(1);
        shell.SetWindowVisible(false);

        session.Time.Advance(TimeSpan.FromSeconds(9)); // background sampling: one sample every 10 s
        Assert.True(shell.IsLive);

        // Restored: the next fast sample gets the full grace period before "stalled".
        shell.SetWindowVisible(true);
        session.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(shell.IsLive);
    }

    [Fact]
    public void A_lost_collector_shows_disconnected_in_the_warning_colour_and_unhealthy_sources()
    {
        var socket = Path.Combine(Path.GetTempPath(), "helm-live-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        var time = new ManualTimeProvider(TestData.Start);
        using var collector = TestData.Session(time);
        var server = new CollectorServer(collector, new CollectorServerOptions { SocketPath = socket, Role = "child" });
        server.Start();
        using var remote = RemoteSession.Connect(new RemoteSessionOptions
        {
            SocketPath = socket, Reconnect = true, ReconnectDelay = TimeSpan.FromSeconds(30), TimeProvider = time,
            ConnectTimeout = TimeSpan.FromSeconds(10), CallTimeout = TimeSpan.FromSeconds(5),
        });
        var shell = Shell(remote, time);
        try
        {
            collector.Tick();
            Assert.True(WaitFor(() => shell.IsLive), "never live");

            server.Dispose();

            // The status is updated on the session's event thread here (inline post): wait for the whole update.
            Assert.True(WaitFor(() => shell.SamplingState == "disconnected · reconnecting" && !shell.SourcesHealthy),
                "not shown as disconnected after the collector went away: " + shell.SamplingState);
            Assert.False(shell.IsLive);
            Assert.True(shell.HasSamplingProblem);
            Assert.False(shell.SourcesHealthy);
        }
        finally
        {
            shell.Dispose();
            server.Dispose();
            File.Delete(socket);
        }
    }

    private static bool WaitFor(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return condition();
    }
}
