using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorSamplerSinkAndLifecycleTests
{
    [Fact]
    public void Sinks_receive_frames_with_sequence_time_timestamp_and_values()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x")) { Values = [1] };
        using var sampler = CreateSampler(time, provider);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        time.SetSeconds(1.5);
        provider.Values = [2];
        sampler.SampleOnce();

        var frames = sink.Frames;
        Assert.Equal([1L, 2], frames.Select(f => f.Sequence));
        Assert.Equal(FakeTimeProvider.Epoch, frames[0].Time);
        Assert.Equal(FakeTimeProvider.Epoch.AddSeconds(1.5), frames[1].Time);
        Assert.Equal(time.GetTimestamp(), frames[1].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(1.5),
            time.GetElapsedTime(frames[0].Timestamp, frames[1].Timestamp));
        Assert.Equal([1.0], frames[0].Values);
        Assert.Equal([2.0], frames[1].Values);
        Assert.Same(sampler.Catalog, frames[1].Catalog);
    }

    [Fact]
    public void Frame_lookups_by_id_and_descriptor()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"), Info("p", "y")) { Values = [1, double.NaN] };
        using var sampler = CreateSampler(time, provider);
        var results = new List<(SensorValue ById, SensorValue ByDescriptor, SensorValue Missing, SensorValue Nan)>();
        sampler.AddSink(new FrameProbe(results));

        sampler.SampleOnce();

        var (byId, byDescriptor, missing, nan) = Assert.Single(results);
        Assert.Equal(1, byId.Raw);
        Assert.Equal(1, byDescriptor.Raw);
        Assert.False(missing.IsAvailable);
        Assert.False(nan.IsAvailable);
    }

    /// <summary>
    /// A sink that cached a descriptor from an older catalog must not silently read another sensor's slot.
    /// <see cref="SensorSnapshot"/> guards against this; <see cref="SampleFrame"/>'s indexer does not.
    /// </summary>
    [Fact]
    public void Frame_indexer_with_a_descriptor_from_an_older_catalog_reads_the_same_sensor()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"), Info("p", "y"))
        {
            ValueOf = static s => s.Key switch { "x" => 1, "y" => 2, _ => 9 },
        };
        provider.OnDiscover = static (self, _) =>
        {
            if (self.DiscoverCount == 1)
            {
                self.Sensors = [Info("p", "new"), Info("p", "x"), Info("p", "y")];
            }
        };
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        using var sampler = CreateSampler(time, provider);
        sampler.Initialize();
        var staleY = sampler.Catalog.Sensors.Single(s => s.Id.Value == "p/y");
        var read = new List<double>();
        sampler.AddSink(new DescriptorProbe(staleY, read));

        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(2, sampler.Catalog.Version);
        Assert.Equal([2.0, 2.0], read);
    }

    [Fact]
    public void Sink_exception_is_recorded_and_other_sinks_are_still_called()
    {
        var time = new FakeTimeProvider();
        using var sampler = CreateSampler(time, new FakeProvider("p", Info("p", "x")));
        var before = new CountingSink();
        var throwing = new ThrowingSink();
        var after = new CountingSink();
        sampler.AddSink(before);
        sampler.AddSink(throwing);
        sampler.AddSink(after);

        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(2, before.Count);
        Assert.Equal(2, throwing.Calls);
        Assert.Equal(2, after.Count);
        Assert.Equal("ThrowingSink: InvalidOperationException: sink failed", sampler.GetStatistics().LastSinkError);
    }

    [Fact]
    public void Catalog_changed_handler_exception_is_recorded_and_sampling_continues()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);
        sampler.CatalogChanged += _ => throw new InvalidOperationException("listener failed");

        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(2, provider.SampleCount);
        Assert.Equal("CatalogChanged: InvalidOperationException: listener failed",
            sampler.GetStatistics().LastSinkError);
    }

    [Fact]
    public void Removed_sink_is_no_longer_called()
    {
        var time = new FakeTimeProvider();
        using var sampler = CreateSampler(time, new FakeProvider("p", Info("p", "x")));
        var kept = new CountingSink();
        var removed = new CountingSink();
        sampler.AddSink(kept);
        sampler.AddSink(removed);

        sampler.SampleOnce();
        sampler.RemoveSink(removed);
        sampler.RemoveSink(new CountingSink());
        sampler.SampleOnce();

        Assert.Equal(2, kept.Count);
        Assert.Equal(1, removed.Count);
    }

    [Fact]
    public void Sequence_counts_ticks_even_without_sinks()
    {
        var time = new FakeTimeProvider();
        using var sampler = CreateSampler(time, new FakeProvider("p", Info("p", "x")));
        sampler.SampleOnce();
        sampler.SampleOnce();
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        Assert.Equal(3, sink.Last.Sequence);
    }

    [Fact]
    public void Add_sink_is_thread_safe_while_sampling()
    {
        var time = new FakeTimeProvider();
        using var sampler = CreateSampler(time, new FakeProvider("p", Info("p", "x")));
        var sinks = new CountingSink[8][];
        var threads = Enumerable.Range(0, sinks.Length).Select(t => new Thread(() =>
        {
            sinks[t] = new CountingSink[50];
            for (var i = 0; i < sinks[t].Length; i++)
            {
                sinks[t][i] = new CountingSink();
                sampler.AddSink(sinks[t][i]);
            }
        })).ToArray();

        foreach (var thread in threads)
        {
            thread.Start();
        }

        while (threads.Any(t => t.IsAlive))
        {
            sampler.SampleOnce();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        sampler.SampleOnce();
        Assert.All(sinks.SelectMany(s => s), sink => Assert.True(sink.Count >= 1));
    }

    [Fact]
    public void Sample_once_from_a_sink_is_rejected_and_recorded()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);
        Exception? reentrant = null;
        sampler.AddSink(new ActionSink(() => reentrant ??= Record.Exception(sampler.SampleOnce)));
        sampler.AddSink(new ActionSink(sampler.SampleOnce));

        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.IsType<InvalidOperationException>(reentrant);
        Assert.Equal(2, provider.SampleCount);
        Assert.Equal(2, sampler.GetStatistics().TickCount);
        Assert.StartsWith("ActionSink: InvalidOperationException", sampler.GetStatistics().LastSinkError,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Sample_once_on_a_second_thread_while_sampling_throws()
    {
        var time = new FakeTimeProvider();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocking = new FakeProvider("blocking", Info("b", "x"))
        {
            OnSample = (_, _, in _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return SampleStatus.Ok;
            },
        };
        using var sampler = CreateSampler(time, blocking);
        var thread = new Thread(sampler.SampleOnce);
        thread.Start();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var exception = Record.Exception(sampler.SampleOnce);
        var initialize = Record.Exception(sampler.Initialize);
        release.Set();
        thread.Join();

        Assert.IsType<InvalidOperationException>(exception);
        Assert.IsType<InvalidOperationException>(initialize);
        sampler.SampleOnce();
        Assert.Equal(2, blocking.SampleCount);
    }

    [Fact]
    public void Provider_statuses_report_name_state_counts_errors_and_durations()
    {
        var time = new FakeTimeProvider();
        var ok = new FakeProvider("ok", Info("ok", "a"), Info("ok", "b"));
        var failing = new FakeProvider("failing", Info("failing", "a")) { Status = SampleStatus.Failed };
        using var sampler = CreateSampler(time, ok, failing);

        var pending = sampler.GetProviderStatuses();
        Assert.Equal(["ok", "failing"], pending.Select(s => s.Name));
        Assert.All(pending, s => Assert.Equal(ProviderState.Pending, s.State));
        Assert.All(pending, s => Assert.Equal(0, s.SampleCount));
        Assert.All(pending, s => Assert.Equal(TimeSpan.Zero, s.AverageSampleDuration));

        sampler.SampleOnce();
        sampler.SampleOnce();

        var statuses = sampler.GetProviderStatuses();
        Assert.Equal(new ProviderStatus("ok", ProviderState.Active, 2, 0, null, 2, statuses[0].LastSampleDuration,
            statuses[0].AverageSampleDuration, statuses[0].Diagnostics), statuses[0]);
        Assert.Empty(statuses[0].Diagnostics);
        Assert.True(statuses[0].LastSampleDuration >= TimeSpan.Zero);
        Assert.True(statuses[0].AverageSampleDuration >= TimeSpan.Zero);
        Assert.Equal("failing", statuses[1].Name);
        Assert.Equal(ProviderState.Failing, statuses[1].State);
        Assert.Equal(1, statuses[1].SensorCount);
        Assert.Equal(2, statuses[1].ConsecutiveFailures);
        Assert.NotNull(statuses[1].LastError);
        Assert.Equal(2, statuses[1].SampleCount);
    }

    [Fact]
    public void Statistics_report_ticks_catalog_and_sensor_count()
    {
        var time = new FakeTimeProvider();
        using var sampler = CreateSampler(time, new FakeProvider("p", Info("p", "a"), Info("p", "b")));

        var empty = sampler.GetStatistics();
        Assert.Equal(0, empty.TickCount);
        Assert.Equal(TimeSpan.Zero, empty.AverageTickDuration);
        Assert.Null(empty.LastSinkError);

        sampler.Initialize();
        sampler.SampleOnce();
        sampler.SampleOnce();
        sampler.SampleOnce();

        var statistics = sampler.GetStatistics();
        Assert.Equal(3, statistics.TickCount);
        Assert.Equal(1, statistics.CatalogVersion);
        Assert.Equal(2, statistics.SensorCount);
        Assert.True(statistics.LastTickDuration >= TimeSpan.Zero);
        Assert.True(statistics.AverageTickDuration >= TimeSpan.Zero);
    }

    [Fact]
    public void Dispose_disposes_every_provider_even_if_one_throws_and_only_once()
    {
        var time = new FakeTimeProvider();
        var first = new FakeProvider("first") { DisposeException = new InvalidOperationException("dispose failed") };
        var second = new FakeProvider("second");
        var third = new FakeProvider("third") { DisposeException = new ObjectDisposedException("x") };
        var sampler = CreateSampler(time, first, second, third);
        sampler.SampleOnce();

        sampler.Dispose();
        sampler.Dispose();

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.Equal(1, third.DisposeCount);
        Assert.Throws<ObjectDisposedException>(sampler.SampleOnce);
        Assert.Throws<ObjectDisposedException>(sampler.Initialize);
    }

    [Fact]
    public void Constructor_validates_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new SensorSampler(null!));
        Assert.Throws<ArgumentException>(() => new SensorSampler([new FakeProvider("a"), null!]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SensorSampler([],
            new SensorSamplerOptions { MaxConsecutiveFailures = 0 }));
        Assert.Throws<ArgumentNullException>(() => new SensorSampler([]).AddSink(null!));
    }

    [Fact]
    public void Sampler_without_providers_publishes_empty_frames()
    {
        var time = new FakeTimeProvider();
        using var sampler = CreateSampler(time);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        Assert.Empty(sink.Last.Values);
        Assert.Equal(1, sink.Last.Catalog.Version);
    }

    private sealed class FrameProbe(
        List<(SensorValue ById, SensorValue ByDescriptor, SensorValue Missing, SensorValue Nan)> results) : ISampleSink
    {
        public void OnSample(in SampleFrame frame)
        {
            var x = frame.Catalog.Sensors[0];
            results.Add((frame.Get(new SensorId("p/x")), frame[x], frame.Get(new SensorId("p/missing")),
                frame.Get(new SensorId("p/y"))));
        }
    }

    private sealed class DescriptorProbe(SensorDescriptor descriptor, List<double> read) : ISampleSink
    {
        public void OnSample(in SampleFrame frame) => read.Add(frame[descriptor].Raw);
    }
}
