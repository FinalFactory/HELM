using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorSamplerActivationTests
{
    [Fact]
    public void Provider_with_only_high_cost_sensors_is_idle_and_not_called_until_requested()
    {
        var time = new FakeTimeProvider();
        var expensive = new FakeProvider("expensive", High("e", "a"), High("e", "b")) { Values = [1, 2] };
        using var sampler = CreateSampler(time, expensive);
        var sink = new RecordingSink();
        sampler.AddSink(sink);

        sampler.SampleOnce();
        sampler.SampleOnce();

        Assert.Equal(0, expensive.SampleCount);
        Assert.Equal(ProviderState.Idle, sampler.GetProviderStatuses()[0].State);
        Assert.True(double.IsNaN(sink.Last.Get("e/a")));

        using (sampler.Request(Id("e/a")))
        {
            time.SetSeconds(1);
            sampler.SampleOnce();

            Assert.Equal(1, expensive.SampleCount);
            Assert.True(expensive.LastContext.IsFirstSample);
            Assert.Equal(ProviderState.Active, sampler.GetProviderStatuses()[0].State);
            Assert.Equal(1, sink.Last.Get("e/a"));
        }

        time.SetSeconds(2);
        sampler.SampleOnce();

        Assert.Equal(1, expensive.SampleCount);
        Assert.Equal(ProviderState.Idle, sampler.GetProviderStatuses()[0].State);
        Assert.True(double.IsNaN(sink.Last.Get("e/a")));
        Assert.True(double.IsNaN(sink.Last.Get("e/b")));
    }

    [Fact]
    public void Requests_are_counted_and_token_dispose_is_idempotent()
    {
        var time = new FakeTimeProvider();
        var expensive = new FakeProvider("expensive", High("e", "a"));
        using var sampler = CreateSampler(time, expensive);
        var first = sampler.Request(Id("e/a"));
        var second = sampler.Request(Id("e/a"));

        sampler.SampleOnce();
        Assert.Equal(1, expensive.SampleCount);

        first.Dispose();
        first.Dispose();
        first.Dispose();
        sampler.SampleOnce();
        Assert.Equal(2, expensive.SampleCount);

        second.Dispose();
        sampler.SampleOnce();
        Assert.Equal(2, expensive.SampleCount);
        Assert.Equal(ProviderState.Idle, sampler.GetProviderStatuses()[0].State);

        second.Dispose();
        sampler.SampleOnce();
        Assert.Equal(2, expensive.SampleCount);
    }

    [Fact]
    public void Provider_is_first_sample_again_after_being_idle()
    {
        var time = new FakeTimeProvider();
        var expensive = new FakeProvider("expensive", High("e", "a"));
        using var sampler = CreateSampler(time, expensive);

        var token = sampler.Request(Id("e/a"));
        sampler.SampleOnce();
        time.SetSeconds(1);
        sampler.SampleOnce();
        token.Dispose();
        time.SetSeconds(2);
        sampler.SampleOnce();
        using var again = sampler.Request(Id("e/a"));
        time.SetSeconds(3);
        sampler.SampleOnce();
        time.SetSeconds(4);
        sampler.SampleOnce();

        Assert.Equal([true, false, true, false], expensive.Contexts.Select(c => c.IsFirstSample));
        Assert.Equal(TimeSpan.Zero, expensive.Contexts[2].Elapsed);
        Assert.Equal(TimeSpan.FromSeconds(1), expensive.Contexts[3].Elapsed);
    }

    [Fact]
    public void Writer_is_active_reflects_requests_for_mixed_cost_providers()
    {
        var time = new FakeTimeProvider();
        var activity = new List<(bool Low, bool High)>();
        var mixed = new FakeProvider("mixed", Info("m", "low"), High("m", "high"))
        {
            OnSample = (self, writer, in _) =>
            {
                activity.Add((writer.IsActive(self.Handles[0]), writer.IsActive(self.Handles[1])));
                return SampleStatus.Ok;
            },
        };
        using var sampler = CreateSampler(time, mixed);

        sampler.SampleOnce();
        var token = sampler.Request(Id("m/high"));
        sampler.SampleOnce();
        token.Dispose();
        sampler.SampleOnce();

        Assert.Equal([(true, false), (true, true), (true, false)], activity);
        Assert.Equal(3, mixed.SampleCount);
    }

    [Fact]
    public void Request_for_a_low_cost_or_unknown_sensor_changes_nothing()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"));
        using var sampler = CreateSampler(time, provider);

        using (sampler.Request(Id("p/x")))
        using (sampler.Request(Id("does/not/exist")))
        {
            sampler.SampleOnce();
        }

        sampler.SampleOnce();
        Assert.Equal(2, provider.SampleCount);
    }

    [Fact]
    public void Requests_survive_topology_changes_and_apply_to_sensors_declared_later()
    {
        var time = new FakeTimeProvider();
        var activity = new List<bool>();
        var provider = new FakeProvider("p", Info("p", "low"));
        provider.OnSample = (self, writer, in _) =>
        {
            if (self.Handles.Length > 1)
            {
                activity.Add(writer.IsActive(self.Handles[1]));
            }

            return self.SampleCount == 1 ? SampleStatus.TopologyChanged : SampleStatus.Ok;
        };
        provider.OnDiscover = static (self, _) =>
        {
            if (self.DiscoverCount == 1)
            {
                self.Sensors = [Info("p", "low"), High("p", "later")];
            }
        };
        using var sampler = CreateSampler(time, provider);
        using var token = sampler.Request(Id("p/later"));

        sampler.SampleOnce();
        sampler.SampleOnce();
        sampler.SampleOnce();

        // The resample right after the rediscovery in tick 1 already sees the request, then ticks 2 and 3.
        Assert.Equal(2, provider.DiscoverCount);
        Assert.Equal(4, provider.SampleCount);
        Assert.Equal([true, true, true], activity);
    }

    [Fact]
    public void Request_on_another_thread_takes_effect_on_the_next_tick()
    {
        var time = new FakeTimeProvider();
        var expensive = new FakeProvider("expensive", High("e", "a"));
        using var sampler = CreateSampler(time, expensive);
        sampler.SampleOnce();

        IDisposable? token = null;
        var thread = new Thread(() => token = sampler.Request(Id("e/a")));
        thread.Start();
        thread.Join();
        sampler.SampleOnce();
        Assert.Equal(1, expensive.SampleCount);

        thread = new Thread(() => token!.Dispose());
        thread.Start();
        thread.Join();
        sampler.SampleOnce();
        Assert.Equal(1, expensive.SampleCount);
    }

    [Fact]
    public void Concurrent_requests_and_releases_balance_out()
    {
        var time = new FakeTimeProvider();
        var expensive = new FakeProvider("expensive", High("e", "a")) { RecordContexts = false };
        using var sampler = CreateSampler(time, expensive);
        sampler.SampleOnce();

        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            for (var i = 0; i < 500; i++)
            {
                sampler.Request(Id("e/a")).Dispose();
            }
        })).ToArray();
        foreach (var thread in threads)
        {
            thread.Start();
        }

        for (var i = 0; i < 200; i++)
        {
            sampler.SampleOnce();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        var countBefore = expensive.SampleCount;
        sampler.SampleOnce();
        Assert.Equal(countBefore, expensive.SampleCount);
        Assert.Equal(ProviderState.Idle, sampler.GetProviderStatuses()[0].State);
    }
}
