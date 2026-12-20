using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorSamplerSamplingTests
{
    [Fact]
    public void Layout_assigns_contiguous_slots_in_provider_order()
    {
        var time = new FakeTimeProvider();
        var a = new FakeProvider("a", Info("a", "x"), Info("a", "y")) { Values = [1, 2] };
        var empty = new FakeProvider("empty");
        var c = new FakeProvider("c", Info("c", "x"), Info("c", "y"), Info("c", "z")) { Values = [3, 4, 5] };
        using var sampler = CreateSampler(time, a, empty, c);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        var sensors = sampler.Catalog.Sensors;
        Assert.Equal(["a/x", "a/y", "c/x", "c/y", "c/z"], sensors.Select(s => s.Id.Value));
        for (var i = 0; i < sensors.Count; i++)
        {
            Assert.Equal(i, sensors[i].Index);
        }

        Assert.Equal(["a", "a", "c", "c", "c"], sensors.Select(s => s.Provider));
        Assert.Equal([1.0, 2, 3, 4, 5], sink.Last.Values);
        Assert.Equal([2, 0, 3], sampler.GetProviderStatuses().Select(s => s.SensorCount));
    }

    [Fact]
    public void Provider_without_sensors_is_still_sampled()
    {
        var time = new FakeTimeProvider();
        var empty = new FakeProvider("empty");
        using var sampler = CreateSampler(time, empty);

        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(2, empty.SampleCount);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
    }

    [Fact]
    public void Every_slot_is_reset_to_NaN_before_sample_so_unwritten_values_are_unavailable()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"), Info("p", "y")) { Values = [10, 20] };
        using var sampler = CreateSampler(time, provider);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        provider.Values = [double.NaN, 21];
        time.AdvanceSeconds(1);
        sampler.SampleOnce();

        Assert.Equal([10.0, 20], sink.Frames[0].Values);
        Assert.True(double.IsNaN(sink.Frames[1].Get("p/x")));
        Assert.Equal(21, sink.Frames[1].Get("p/y"));
    }

    [Fact]
    public void Writer_stores_NaN_for_non_finite_values()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "nan"), Info("p", "pos"), Info("p", "neg"), Info("p", "ok"),
            Info("p", "unavailable"))
        {
            Values = [double.NaN, double.PositiveInfinity, double.NegativeInfinity, -3.5, 7],
            OnSample = static (self, writer, in _) =>
            {
                for (var i = 0; i < self.Handles.Length; i++)
                {
                    writer.Set(self.Handles[i], self.Values[i]);
                }

                writer.SetUnavailable(self.Handles[4]);
                return SampleStatus.Ok;
            },
        };
        using var sampler = CreateSampler(time, provider);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();

        var frame = sink.Last;
        Assert.True(double.IsNaN(frame.Get("p/nan")));
        Assert.True(double.IsNaN(frame.Get("p/pos")));
        Assert.True(double.IsNaN(frame.Get("p/neg")));
        Assert.Equal(-3.5, frame.Get("p/ok"));
        Assert.True(double.IsNaN(frame.Get("p/unavailable")));
    }

    [Fact]
    public void Writer_maps_handles_to_slots_and_reports_activation()
    {
        var values = new double[3];
        bool[] active = [true, false, true];
        var writer = new SensorWriter(values, active);
        var first = new SensorHandle(0);
        var second = new SensorHandle(1);
        var third = new SensorHandle(2);

        writer.Set(first, 1.5);
        writer.Set(second, double.PositiveInfinity);
        writer.Set(third, 3);
        writer.SetUnavailable(third);

        Assert.Equal(1.5, values[0]);
        Assert.True(double.IsNaN(values[1]));
        Assert.True(double.IsNaN(values[2]));
        Assert.True(writer.IsActive(first));
        Assert.False(writer.IsActive(second));
        Assert.False(default(SensorHandle).IsValid);
        Assert.True(first.IsValid);
        Assert.NotEqual(first, second);
        Assert.Equal(first, new SensorHandle(0));
    }

    [Fact]
    public void Context_reports_first_sample_and_elapsed_fake_time()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);

        var start = time.GetTimestamp();
        sampler.SampleOnce();
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        time.AdvanceSeconds(1.5);
        sampler.SampleOnce();

        Assert.Equal(3, provider.Contexts.Count);
        Assert.True(provider.Contexts[0].IsFirstSample);
        Assert.Equal(TimeSpan.Zero, provider.Contexts[0].Elapsed);
        Assert.Equal(start, provider.Contexts[0].Timestamp);
        Assert.False(provider.Contexts[1].IsFirstSample);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Contexts[1].Elapsed);
        Assert.False(provider.Contexts[2].IsFirstSample);
        Assert.Equal(TimeSpan.FromSeconds(1.5), provider.Contexts[2].Elapsed);
        Assert.Equal(time.GetTimestamp(), provider.Contexts[2].Timestamp);
    }

    [Fact]
    public void Context_elapsed_uses_the_time_provider_frequency()
    {
        var time = new FakeTimeProvider(frequency: 1_000);
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);

        sampler.SampleOnce();
        time.AdvanceSeconds(2.25);
        sampler.SampleOnce();

        Assert.Equal(TimeSpan.FromSeconds(2.25), provider.LastContext.Elapsed);
    }

    [Fact]
    public void Context_is_first_sample_again_after_a_failure()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.Failed);
        using var sampler = CreateSampler(time, provider);

        for (var i = 0; i < 4; i++)
        {
            sampler.SampleOnce();
            time.AdvanceSeconds(1);
        }

        Assert.Equal([true, false, true, false], provider.Contexts.Select(c => c.IsFirstSample));
        Assert.Equal(TimeSpan.Zero, provider.Contexts[2].Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Contexts[3].Elapsed);
    }

    [Fact]
    public void Context_keeps_its_timing_across_a_topology_change()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        using var sampler = CreateSampler(time, provider);

        for (var i = 0; i < 4; i++)
        {
            sampler.SampleOnce();
            time.AdvanceSeconds(1);
        }

        // Tick 2 samples twice: the change, then the resample after rediscovery with the same timestamp and the
        // elapsed time since the last successful sample. Devices that stayed keep their rates.
        Assert.Equal(2, provider.DiscoverCount);
        Assert.Equal([true, false, false, false, false], provider.Contexts.Select(c => c.IsFirstSample));
        Assert.Equal(provider.Contexts[1].Timestamp, provider.Contexts[2].Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Contexts[1].Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Contexts[2].Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Contexts[3].Elapsed);
    }

    [Fact]
    public void Context_is_first_sample_again_after_a_fault_retry()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.Failed);
        using var sampler = CreateSampler(time, new SensorSamplerOptions
        {
            MaxConsecutiveFailures = 1,
            FaultRetryDelay = TimeSpan.FromSeconds(1),
        }, provider);

        for (var i = 0; i < 5; i++)
        {
            sampler.SampleOnce();
            time.AdvanceSeconds(1);
        }

        // t0 ok, t1 fails and faults, t2 the retry rediscovers, t3 starts over, t4 has a rate again.
        Assert.Equal(2, provider.DiscoverCount);
        Assert.Equal([true, false, true, false], provider.Contexts.Select(c => c.IsFirstSample));
        Assert.Equal(TimeSpan.Zero, provider.Contexts[2].Elapsed);
    }

    [Fact]
    public void Provider_that_returns_topology_changed_twice_is_resampled_once_and_rediscovered_next_tick()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x")) { Values = [7] };
        var other = new FakeProvider("other", Info("o", "y")) { Values = [1] };
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        using var sampler = CreateSampler(time, provider, other);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        time.SetSeconds(1);
        sampler.SampleOnce();

        // One resample per tick, never a loop: the second change waits for the next tick and nothing is kept.
        Assert.Equal(3, provider.SampleCount);
        Assert.Equal(2, provider.DiscoverCount);
        Assert.True(double.IsNaN(sink.Last.Get("p/x")));
        Assert.Equal(1, sink.Last.Get("o/y"));

        time.SetSeconds(2);
        sampler.SampleOnce();

        Assert.Equal(3, provider.DiscoverCount);
        Assert.Equal(4, provider.SampleCount);
        Assert.Equal(7, sink.Last.Get("p/x"));
        // Still measured from the last successful sample at t = 0.
        Assert.False(provider.LastContext.IsFirstSample);
        Assert.Equal(TimeSpan.FromSeconds(2), provider.LastContext.Elapsed);
        Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);

        time.SetSeconds(3);
        sampler.SampleOnce();
        Assert.Equal(3, provider.DiscoverCount);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.LastContext.Elapsed);
    }

    [Fact]
    public void Provider_without_hardware_is_sampled_at_its_interval_and_can_hotplug_a_device()
    {
        var time = new FakeTimeProvider();
        var hotplug = new FakeProvider("hotplug")
        {
            MinimumInterval = TimeSpan.FromSeconds(5),
            ValueOf = static _ => 80,
        };
        var cpu = new FakeProvider("cpu", Info("cpu", "x")) { Values = [3] };
        using var sampler = CreateSampler(time, hotplug, cpu);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        var sampledAt = new List<int>();
        for (var second = 0; second <= 10; second++)
        {
            if (second == 10)
            {
                // The rescan at t = 10 finds a device.
                hotplug.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
                hotplug.Sensors = [Info("battery/0", "level", SensorKind.Level)];
            }

            var before = hotplug.SampleCount;
            time.SetSeconds(second);
            sampler.SampleOnce();
            if (hotplug.SampleCount > before)
            {
                sampledAt.Add(second);
            }
        }

        Assert.Equal([0, 5, 10], sampledAt);
        Assert.Equal(1, sampler.GetProviderStatuses()[0].SensorCount);
        Assert.Equal(2, sampler.Catalog.Version);
        Assert.Equal(80, sink.Last.Get("battery/0/level"));
        Assert.Equal(3, sink.Last.Get("cpu/x"));
        Assert.Equal(["battery/0/level", "cpu/x"], sampler.Catalog.Sensors.Select(s => s.Id.Value));
    }

    [Fact]
    public void Public_context_factory_keeps_its_arguments()
    {
        var context = SampleContext.Create(123, TimeSpan.FromSeconds(2), isFirstSample: true);

        Assert.Equal(123, context.Timestamp);
        Assert.Equal(TimeSpan.FromSeconds(2), context.Elapsed);
        Assert.True(context.IsFirstSample);
    }

    [Fact]
    public void Provider_with_minimum_interval_is_sampled_only_when_due_on_one_second_ticks()
    {
        var time = new FakeTimeProvider();
        var slow = new FakeProvider("slow", Info("slow", "x")) { MinimumInterval = TimeSpan.FromSeconds(5) };
        var fast = new FakeProvider("fast", Info("fast", "x"));
        using var sampler = CreateSampler(time, slow, fast);

        var sampledAt = new List<int>();
        for (var second = 0; second <= 11; second++)
        {
            time.SetSeconds(second);
            var before = slow.SampleCount;
            sampler.SampleOnce();
            if (slow.SampleCount > before)
            {
                sampledAt.Add(second);
            }
        }

        Assert.Equal([0, 5, 10], sampledAt);
        Assert.Equal(12, fast.SampleCount);
        Assert.Equal(TimeSpan.FromSeconds(5), slow.Contexts[1].Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(5), slow.Contexts[2].Elapsed);
    }

    [Fact]
    public void Due_tolerance_boundary_is_inclusive_at_ninety_percent_of_the_interval()
    {
        var time = new FakeTimeProvider();
        var slow = new FakeProvider("slow", Info("slow", "x")) { MinimumInterval = TimeSpan.FromSeconds(5) };
        using var sampler = CreateSampler(time, slow);

        sampler.SampleOnce();
        time.SetSeconds(4.4999);
        sampler.SampleOnce();
        Assert.Equal(1, slow.SampleCount);

        time.SetSeconds(4.5);
        sampler.SampleOnce();
        Assert.Equal(2, slow.SampleCount);
        Assert.Equal(TimeSpan.FromSeconds(4.5), slow.LastContext.Elapsed);

        // The next interval is measured from the 4.5 s sample, not from a nominal 5 s grid.
        time.SetSeconds(8.9);
        sampler.SampleOnce();
        Assert.Equal(2, slow.SampleCount);
        time.SetSeconds(9.0);
        sampler.SampleOnce();
        Assert.Equal(3, slow.SampleCount);
    }

    [Fact]
    public void Due_tolerance_of_one_requires_the_full_interval()
    {
        var time = new FakeTimeProvider();
        var slow = new FakeProvider("slow", Info("slow", "x")) { MinimumInterval = TimeSpan.FromSeconds(5) };
        using var sampler = CreateSampler(time, new SensorSamplerOptions { DueTolerance = 1.0 }, slow);

        sampler.SampleOnce();
        time.SetSeconds(4.99);
        sampler.SampleOnce();
        Assert.Equal(1, slow.SampleCount);
        time.SetSeconds(5);
        sampler.SampleOnce();
        Assert.Equal(2, slow.SampleCount);
    }

    [Fact]
    public void Throttled_provider_keeps_its_values_between_samples()
    {
        var time = new FakeTimeProvider();
        var slow = new FakeProvider("slow", Info("slow", "x")) { MinimumInterval = TimeSpan.FromSeconds(5) };
        using var sampler = CreateSampler(time, slow);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        for (var second = 0; second <= 5; second++)
        {
            time.SetSeconds(second);
            slow.Values = [42 + second];
            sampler.SampleOnce();
        }

        Assert.Equal([42.0, 42, 42, 42, 42, 47], sink.Frames.Select(f => f.Get("slow/x")));
    }

    [Fact]
    public void Throttled_provider_that_failed_is_retried_on_the_next_tick()
    {
        var time = new FakeTimeProvider();
        var slow = new FakeProvider("slow", Info("slow", "x")) { MinimumInterval = TimeSpan.FromSeconds(5) };
        slow.StatusQueue.Enqueue(SampleStatus.Failed);
        using var sampler = CreateSampler(time, slow);

        sampler.SampleOnce();
        time.SetSeconds(1);
        sampler.SampleOnce();

        Assert.Equal(2, slow.SampleCount);
        Assert.True(slow.LastContext.IsFirstSample);
    }
}
