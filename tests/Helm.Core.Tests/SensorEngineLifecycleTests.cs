using System.Diagnostics;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

/// <summary>
/// Lifecycle races and on-demand timing of <see cref="SensorEngine"/>. Real threads: every call that could deadlock runs
/// on a task with a timeout, and timing assertions are lower bounds only, so a loaded machine cannot fail them.
/// </summary>
public sealed class SensorEngineLifecycleTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongInterval = TimeSpan.FromMinutes(10);

    // Slack for the few microseconds between a tick's start and its provider call, and for timer granularity.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(25);

    [Fact]
    public void Stop_from_a_sink_on_the_sampling_thread_returns_and_stops_sampling()
    {
        SensorEngine? engine = null;
        var frames = 0;
        using var stopReturned = new ManualResetEventSlim();
        var sink = new ActionSink(() =>
        {
            if (Interlocked.Increment(ref frames) == 2)
            {
                engine!.Stop();
                stopReturned.Set();
            }
        });
        engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), TimeSpan.FromMilliseconds(50));
        using var owner = engine;
        engine.Sampler.AddSink(sink);

        engine.Start();

        Assert.True(stopReturned.Wait(Generous), "Stop on the sampling thread did not return.");
        Assert.False(engine.IsRunning);
        // Joining from another thread now finishes too: the loop really ended.
        Assert.True(CompletesWithin(engine.Stop), "Stop after a self-stop deadlocked.");
        Thread.Sleep(200);
        Assert.Equal(2, Volatile.Read(ref frames));

        // The engine can be started again afterwards.
        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref frames) >= 4, Generous));
        Assert.True(CompletesWithin(engine.Stop));
    }

    [Fact]
    public void Stop_from_a_catalog_changed_handler_does_not_deadlock()
    {
        var provider = new FakeProvider("p", Info("p", "x"));
        using var engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
        using var handled = new ManualResetEventSlim();
        engine.Sampler.CatalogChanged += _ =>
        {
            engine.Stop();
            handled.Set();
        };

        engine.Start();

        Assert.True(handled.Wait(Generous), "Stop from CatalogChanged did not return.");
        Assert.True(CompletesWithin(engine.Stop), "The sampling thread did not end.");
        Assert.False(engine.IsRunning);
        // The tick that raised CatalogChanged still finished; no further tick ran.
        Assert.Equal(1, provider.SampleCount);
    }

    [Fact]
    public void Dispose_from_a_sink_on_the_sampling_thread_disposes_after_the_tick_without_deadlock()
    {
        var provider = new DisposeOrderProvider();
        SensorEngine? engine = null;
        var frames = 0;
        using var disposeReturned = new ManualResetEventSlim();
        var sink = new ActionSink(() =>
        {
            if (Interlocked.Increment(ref frames) == 2)
            {
                engine!.Dispose();
                disposeReturned.Set();
            }
        });
        engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
        engine.Sampler.AddSink(sink);

        engine.Start();

        Assert.True(disposeReturned.Wait(Generous), "Dispose on the sampling thread did not return.");
        Assert.True(SpinWait.SpinUntil(() => provider.DisposeCount == 1, Generous), "Providers were never disposed.");
        Assert.True(CompletesWithin(engine.Dispose), "Second Dispose deadlocked.");
        Assert.Equal(1, provider.DisposeCount);
        Assert.Equal(0, provider.Violations);
        Assert.Equal(2, provider.SampleCount);
        Assert.False(engine.IsRunning);
        Assert.Throws<ObjectDisposedException>(engine.Start);
    }

    /// <summary>
    /// After a Dispose from another thread, Stop is a no-op. After a Dispose from a sink it must be one too: a host
    /// that calls Stop during shutdown must not crash because a sink disposed the engine first.
    /// </summary>
    [Fact]
    public void Stop_after_a_dispose_from_the_sampling_thread_is_a_no_op()
    {
        var provider = new DisposeOrderProvider();
        SensorEngine? engine = null;
        var sink = new ActionSink(() => engine!.Dispose());
        engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
        engine.Sampler.AddSink(sink);
        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.DisposeCount == 1, Generous), "Providers were never disposed.");

        Assert.True(CompletesWithin(engine.Stop), "Stop after Dispose deadlocked.");
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public void Start_while_a_stop_is_in_progress_ends_running()
    {
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var blockNext = 0;
        var provider = new FakeProvider("p")
        {
            RecordContexts = false,
            OnSample = (_, _, in _) =>
            {
                if (Interlocked.Exchange(ref blockNext, 0) == 1)
                {
                    entered.Set();
                    gate.Wait(Generous);
                }

                return SampleStatus.Ok;
            },
        };
        using var engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);
        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));

        // A tick is in progress; Stop on one thread waits for it, Start arrives on another meanwhile.
        Volatile.Write(ref blockNext, 1);
        Assert.True(entered.Wait(Generous));
        var stop = StartThread(engine.Stop);
        Assert.True(SpinWait.SpinUntil(() => !engine.IsRunning, Generous), "Stop was not requested.");
        var start = StartThread(engine.Start);
        Thread.Sleep(100);
        Assert.True(start.IsAlive, "Start returned while the old sampling thread was still stopping.");

        gate.Set();
        Assert.True(stop.Join(Generous) && start.Join(Generous), "Stop or Start did not finish.");

        // The later Start wins: sampling continues on a new thread.
        Assert.True(engine.IsRunning);
        var count = sink.Count;
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= count + 2, Generous), "No ticks after the restart.");
        Assert.True(CompletesWithin(engine.Stop));
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public void Start_on_the_sampling_thread_while_it_is_stopping_throws()
    {
        SensorEngine? engine = null;
        Exception? caught = null;
        var frames = 0;
        using var done = new ManualResetEventSlim();
        var sink = new ActionSink(() =>
        {
            if (Interlocked.Increment(ref frames) == 1)
            {
                engine!.Stop();
                caught = Record.Exception(engine.Start);
                done.Set();
            }
        });
        engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), TimeSpan.FromMilliseconds(50));
        using var owner = engine;
        engine.Sampler.AddSink(sink);

        engine.Start();

        Assert.True(done.Wait(Generous));
        Assert.IsType<InvalidOperationException>(caught);
        Assert.True(CompletesWithin(engine.Stop));
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public void Dispose_racing_start_never_disposes_providers_mid_sample()
    {
        for (var round = 0; round < 40; round++)
        {
            var provider = new DisposeOrderProvider { SampleTime = TimeSpan.FromMilliseconds(2) };
            var engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(50));
            using var barrier = new Barrier(2);
            var start = StartThread(() =>
            {
                barrier.SignalAndWait();
                try
                {
                    engine.Start();
                }
                catch (ObjectDisposedException)
                {
                    // Dispose won the race: fine, as long as nothing runs afterwards.
                }
            });
            var dispose = StartThread(() =>
            {
                barrier.SignalAndWait();
                engine.Dispose();
            });

            Assert.True(start.Join(Generous) && dispose.Join(Generous), $"Round {round} deadlocked.");
            var samples = provider.SampleCount;
            Thread.Sleep(5);
            Assert.Equal(0, provider.Violations);
            Assert.Equal(1, provider.DisposeCount);
            Assert.Equal(samples, provider.SampleCount);
            Assert.False(engine.IsRunning);
        }
    }

    [Fact]
    public void Sample_now_right_after_a_tick_waits_the_minimum_on_demand_spacing_and_adds_one_tick()
    {
        var stamps = new List<long>();
        var provider = new FakeProvider("p")
        {
            RecordContexts = false,
            OnSample = (_, _, in _) =>
            {
                lock (stamps)
                {
                    stamps.Add(Stopwatch.GetTimestamp());
                }

                return SampleStatus.Ok;
            },
        };
        SensorEngine? engine = null;
        var frames = 0;
        var sink = new ActionSink(() =>
        {
            // Requested during tick 2, right after its sample: a third tick must still keep its distance.
            if (Interlocked.Increment(ref frames) == 2)
            {
                engine!.SampleNow();
            }
        });
        engine = new SensorEngine(new SensorSampler([provider]), LongInterval);
        using var owner = engine;
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref frames) >= 1, Generous));
        engine.SampleNow();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref frames) >= 3, Generous), "SampleNow added no tick.");
        Thread.Sleep(600);

        Assert.Equal(3, Volatile.Read(ref frames));
        engine.Stop();
        long[] taken;
        lock (stamps)
        {
            taken = [.. stamps];
        }

        var gap = Stopwatch.GetElapsedTime(taken[1], taken[2]);
        Assert.True(gap >= SensorEngine.MinimumOnDemandSpacing - Slack, $"On-demand tick followed after only {gap}.");
        Assert.Equal(TimeSpan.FromMilliseconds(250), SensorEngine.MinimumOnDemandSpacing);
    }

    [Fact]
    public void Sample_now_during_an_overrunning_tick_adds_exactly_one_tick()
    {
        var stamps = new List<long>();
        SensorEngine? engine = null;
        var provider = new FakeProvider("p")
        {
            RecordContexts = false,
            OnSample = (self, _, in _) =>
            {
                lock (stamps)
                {
                    stamps.Add(Stopwatch.GetTimestamp());
                }

                if (self.SampleCount == 2)
                {
                    // Tick 2 overruns the 200 ms interval and a SampleNow arrives during it.
                    engine!.SampleNow();
                    Thread.Sleep(300);
                }

                return SampleStatus.Ok;
            },
        };
        engine = new SensorEngine(new SensorSampler([provider]), TimeSpan.FromMilliseconds(200));
        using var owner = engine;

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.SampleCount >= 4, Generous));
        engine.Stop();
        long[] taken;
        lock (stamps)
        {
            taken = [.. stamps];
        }

        // Tick 3 follows the overrun at once; tick 4 waits a full interval instead of a second immediate tick.
        var gap = Stopwatch.GetElapsedTime(taken[2], taken[3]);
        Assert.True(gap >= TimeSpan.FromMilliseconds(200) - Slack, $"Tick 4 followed tick 3 after only {gap}.");
    }

    [Fact]
    public void Repeated_interval_changes_never_cause_an_extra_tick()
    {
        using var engine = new SensorEngine(new SensorSampler([new FakeProvider("p")]), LongInterval);
        var sink = new CountingSink();
        engine.Sampler.AddSink(sink);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 1, Generous));
        for (var i = 0; i < 50; i++)
        {
            engine.Interval = TimeSpan.FromMinutes(1 + (i % 5));
        }

        Thread.Sleep(300);

        Assert.Equal(1, sink.Count);
        engine.Stop();
    }

    [Fact]
    public void Shorter_interval_is_measured_from_the_previous_tick_not_applied_immediately()
    {
        var stamps = new List<long>();
        var provider = new FakeProvider("p")
        {
            RecordContexts = false,
            OnSample = (_, _, in _) =>
            {
                lock (stamps)
                {
                    stamps.Add(Stopwatch.GetTimestamp());
                }

                return SampleStatus.Ok;
            },
        };
        using var engine = new SensorEngine(new SensorSampler([provider]), LongInterval);

        engine.Start();
        Assert.True(SpinWait.SpinUntil(() => provider.SampleCount >= 1, Generous));
        engine.Interval = TimeSpan.FromMilliseconds(400);
        Assert.True(SpinWait.SpinUntil(() => provider.SampleCount >= 2, Generous), "The new interval never applied.");
        engine.Stop();
        long[] taken;
        lock (stamps)
        {
            taken = [.. stamps];
        }

        // The first tick includes discovery, so allow more than the usual slack before its sample.
        var gap = Stopwatch.GetElapsedTime(taken[0], taken[1]);
        Assert.True(gap >= TimeSpan.FromMilliseconds(300), $"Interval change caused a tick after only {gap}.");
    }

    /// <summary>
    /// Runs <paramref name="action"/> on a new thread; false when it did not finish in time (a deadlock). An exception
    /// it throws is rethrown here, so it fails the test instead of crashing the test host.
    /// </summary>
    private static bool CompletesWithin(Action action)
    {
        Exception? error = null;
        var thread = StartThread(() =>
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // Handed to the test thread below.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                error = ex;
            }
        });
        if (!thread.Join(Generous))
        {
            return false;
        }

        if (error is not null)
        {
            throw new InvalidOperationException($"The call threw {error.GetType().Name}: {error.Message}", error);
        }

        return true;
    }

    private static Thread StartThread(Action action)
    {
        var thread = new Thread(() => action()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    /// <summary>Records every ordering violation between sampling and disposal.</summary>
    private sealed class DisposeOrderProvider : ISensorProvider
    {
        private int _inSample;
        private int _disposed;
        private int _violations;
        private int _sampleCount;
        private int _disposeCount;
        private SensorHandle _handle;

        public string Name => "order";

        public TimeSpan MinimumInterval => TimeSpan.Zero;

        public TimeSpan SampleTime { get; init; }

        /// <summary>Dispose during Sample, or Sample after Dispose.</summary>
        public int Violations => Volatile.Read(ref _violations);

        public int SampleCount => Volatile.Read(ref _sampleCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Discover(ISensorRegistrar registrar) => _handle = registrar.AddSensor(Info("order", "x"));

        public SampleStatus Sample(SensorWriter writer, in SampleContext context)
        {
            Interlocked.Increment(ref _sampleCount);
            Volatile.Write(ref _inSample, 1);
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Increment(ref _violations);
            }

            if (SampleTime > TimeSpan.Zero)
            {
                Thread.Sleep(SampleTime);
            }

            writer.Set(_handle, 1);
            Volatile.Write(ref _inSample, 0);
            return SampleStatus.Ok;
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _inSample) != 0)
            {
                Interlocked.Increment(ref _violations);
            }

            Volatile.Write(ref _disposed, 1);
            Interlocked.Increment(ref _disposeCount);
        }
    }
}
