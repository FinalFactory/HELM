using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

/// <summary>
/// Real-thread tests. Assertions wait for conditions with generous timeouts instead of asserting exact timing, so
/// they stay reliable on a loaded CI machine.
/// </summary>
public sealed class SensorEngineTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    // Long enough that no regular tick happens during a test, short enough to stay clear of the interval overflow
    // covered by Interval_longer_than_a_day_does_not_overflow_into_a_busy_loop.
    private static readonly TimeSpan LongInterval = TimeSpan.FromMinutes(10);

    [Fact]
    public void Start_runs_ticks_on_a_background_thread_and_stop_joins_it()
    {
        var sampleThreads = new HashSet<int>();
        var provider = new FakeProvider("p", Info("p", "x"))
        {
            RecordContexts = false,
            OnSample = (_, _, in _) =>
            {
                lock (sampleThreads)
                {
                    sampleThreads.Add(Environment.CurrentManagedThreadId);
                }

                return SampleStatus.Ok;
            },
        };
        using var engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        Assert.False(engine.IsRunning);
        engine.Start();
        engine.Start();
        Assert.True(engine.IsRunning);
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 5, Generous), $"Only {sink.Count} ticks.");
        engine.Stop();

        Assert.False(engine.IsRunning);
        var afterStop = sink.Count;
        Thread.Sleep(200);
        Assert.Equal(afterStop, sink.Count);
        var thread = Assert.Single(sampleThreads);
        Assert.NotEqual(Environment.CurrentManagedThreadId, thread);
        Assert.Null(engine.LastError);
    }

    [Fact]
    public void Ticks_follow_the_interval_roughly()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), TimeSpan.FromMilliseconds(100));
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 6, Generous));
        var elapsed = watch.Elapsed;
        engine.Stop();

        // Six ticks at 100 ms need at least ~500 ms; the upper bound only guards against a runaway loop.
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(400), $"Six ticks took only {elapsed}.");
    }

    [Fact]
    public void Interval_change_applies_while_running()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), LongInterval);
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));
        Thread.Sleep(200);
        Assert.Equal(1, sink.Count);

        engine.Interval = TimeSpan.FromMilliseconds(50);
        Assert.Equal(TimeSpan.FromMilliseconds(50), engine.Interval);
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 5, Generous), $"Only {sink.Count} ticks.");
        engine.Stop();
    }

    [Fact]
    public void Interval_change_replans_the_wait_without_an_immediate_extra_tick()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), LongInterval);
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));
        engine.Interval = TimeSpan.FromMinutes(5);
        Thread.Sleep(300);

        Assert.Equal(1, sink.Count);
        engine.Stop();
    }

    /// <summary>
    /// The wait deadline is computed as <c>Stopwatch.Frequency * Interval.Ticks</c>, which overflows <see cref="long"/>
    /// above about 25.6 h with the 10 MHz Windows stopwatch and above about 15.4 min with the 1 GHz Linux/macOS one.
    /// The deadline then lies in the past and the engine samples in a tight loop.
    /// </summary>
    [Fact]
    public void Interval_longer_than_a_day_does_not_overflow_into_a_busy_loop()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), TimeSpan.FromDays(2));
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));
        Thread.Sleep(300);
        var count = sink.Count;
        engine.Stop();

        Assert.True(count == 1, $"{count} ticks in 300 ms with a two-day interval.");
    }

    [Fact]
    public void Sample_now_wakes_the_engine_for_an_extra_tick()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), LongInterval);
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));
        engine.SampleNow();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 2, Generous));
        engine.SampleNow();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 3, Generous));
        engine.Stop();
    }

    [Fact]
    public void Stop_waits_for_the_running_tick_to_finish()
    {
        using var entered = new ManualResetEventSlim();
        var inSample = 0;
        var provider = new FakeProvider("slow")
        {
            RecordContexts = false,
            OnSample = (_, _, in _) =>
            {
                Volatile.Write(ref inSample, 1);
                entered.Set();
                Thread.Sleep(300);
                Volatile.Write(ref inSample, 0);
                return SampleStatus.Ok;
            },
        };
        using var engine = new SensorEngine(new SensorSampler([provider]), LongInterval);

        engine.Start();
        Assert.True(entered.Wait(Generous));
        engine.Stop();

        Assert.Equal(0, Volatile.Read(ref inSample));
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public void Engine_can_be_restarted_after_stop()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), TimeSpan.FromMilliseconds(50));
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 2, Generous));
        engine.Stop();
        var stopped = sink.Count;
        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= stopped + 2, Generous));
        engine.Stop();
    }

    [Fact]
    public void Dispose_stops_the_thread_and_disposes_the_sampler_and_start_afterwards_throws()
    {
        var provider = new FakeProvider("p");
        var engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);
        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));

        engine.Dispose();
        engine.Dispose();

        Assert.False(engine.IsRunning);
        Assert.Equal(1, provider.DisposeCount);
        Assert.Throws<ObjectDisposedException>(engine.Start);
        Assert.Throws<ObjectDisposedException>(engine.Sampler.SampleOnce);
    }

    [Fact]
    public void Sampling_loop_errors_are_recorded_and_the_loop_keeps_running()
    {
        var sampler = new SensorSampler([new FakeProvider("p")]);
        using var engine = new SensorEngine(sampler, TimeSpan.FromMilliseconds(50));
        var sink = new CountingSink();
        sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));
        sampler.Dispose();

        Assert.True(SpinWait.SpinUntil(() => engine.LastError is not null, Generous));
        Assert.StartsWith("ObjectDisposedException", engine.LastError, StringComparison.Ordinal);
        Assert.True(engine.IsRunning);
        engine.Stop();
    }

    [Fact]
    public void Constructor_and_interval_validate_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new SensorEngine(null!, TimeSpan.FromSeconds(1)));
        using var sampler = new SensorSampler([]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SensorEngine(sampler, TimeSpan.FromMilliseconds(49)));
        using var engine = new SensorEngine(sampler, TimeSpan.FromMilliseconds(50));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Interval = TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromMilliseconds(50), SensorEngine.MinimumInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(50), engine.Interval);
    }
}
