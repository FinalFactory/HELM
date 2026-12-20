using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using static Helm.Core.Tests.Fakes.TestSensors;

namespace Helm.Core.Tests;

public sealed class SensorSnapshotStoreTests
{
    [Fact]
    public void Empty_store_captures_an_empty_snapshot()
    {
        var store = new SensorSnapshotStore();

        var snapshot = store.Capture();

        Assert.Same(SensorCatalog.Empty, snapshot.Catalog);
        Assert.Equal(0, snapshot.Values.Length);
        Assert.Equal(0, snapshot.Sequence);
        Assert.False(store.Get(Id("cpu/utilization")).IsAvailable);
    }

    [Fact]
    public void Capture_is_an_independent_copy()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x", role: SensorRole.CpuTotalUtilization), Info("p", "y"))
        {
            Values = [1, double.NaN],
        };
        using var sampler = CreateSampler(time, provider);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);

        sampler.SampleOnce();
        var first = store.Capture();
        provider.Values = [2, 3];
        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        var second = store.Capture();

        Assert.Equal(1, first.Get(Id("p/x")).Raw);
        Assert.False(first.Get(Id("p/y")).IsAvailable);
        Assert.Equal(1, first.Sequence);
        Assert.Equal(FakeTimeProvider.Epoch, first.Time);
        Assert.Equal(2, second.Get(Id("p/x")).Raw);
        Assert.Equal(3, second.Get(Id("p/y")).Raw);
        Assert.Equal(2, second.Sequence);
        Assert.Equal(FakeTimeProvider.Epoch.AddSeconds(1), second.Time);
        Assert.Equal(2, second.Get(SensorRole.CpuTotalUtilization).Raw);
        Assert.False(second.Get(SensorRole.GpuPower).IsAvailable);
        Assert.False(second.Get(Id("p/missing")).IsAvailable);
    }

    [Fact]
    public void Get_reads_the_latest_value_by_id()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x")) { Values = [7] };
        using var sampler = CreateSampler(time, provider);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);

        sampler.SampleOnce();

        Assert.Equal(7, store.Get(Id("p/x")).Raw);
        Assert.False(store.Get(Id("p/missing")).IsAvailable);
    }

    [Fact]
    public void Catalog_change_reallocates_the_buffer()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"))
        {
            ValueOf = static s => s.Key == "x" ? 1 : 2,
        };
        // Tick 1 is normal; tick 2 changes topology, is rediscovered and resampled, and publishes version 2.
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        provider.OnDiscover = static (self, _) =>
        {
            if (self.DiscoverCount == 1)
            {
                self.Sensors = [Info("p", "x"), Info("p", "y")];
            }
        };
        using var sampler = CreateSampler(time, provider);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);

        sampler.SampleOnce();
        var before = store.Capture();
        sampler.SampleOnce();
        var after = store.Capture();

        Assert.Equal(1, before.Values.Length);
        Assert.Equal(1, before.Catalog.Version);
        Assert.Equal(2, after.Values.Length);
        Assert.Equal(2, after.Catalog.Version);
        Assert.Equal(2, store.Get(Id("p/y")).Raw);
        Assert.Equal(1, store.Get(Id("p/x")).Raw);
        Assert.Equal(1, before.Get(Id("p/x")).Raw);
    }

    [Fact]
    public void Updated_is_raised_after_each_frame_with_the_new_values_visible()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x")) { Values = [5] };
        using var sampler = CreateSampler(time, provider);
        var store = new SensorSnapshotStore();
        var seen = new List<double>();
        store.Updated += () => seen.Add(store.Get(Id("p/x")).Raw);
        sampler.AddSink(store);

        sampler.SampleOnce();
        provider.Values = [6];
        sampler.SampleOnce();

        Assert.Equal([5.0, 6], seen);
    }

    [Fact]
    public void Snapshot_indexer_with_a_descriptor_from_another_catalog_version_falls_back_to_the_id()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "x"), Info("p", "y"))
        {
            ValueOf = static s => s.Key switch { "x" => 1, "y" => 2, _ => 9 },
        };
        provider.StatusQueue.Enqueue(SampleStatus.Ok);
        provider.StatusQueue.Enqueue(SampleStatus.TopologyChanged);
        provider.OnDiscover = static (self, _) =>
        {
            if (self.DiscoverCount == 1)
            {
                self.Sensors = [Info("p", "new"), Info("p", "x")];
            }
        };
        using var sampler = CreateSampler(time, provider);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);
        sampler.SampleOnce();

        // Tick 1 publishes version 1; tick 2 changes topology and publishes version 2 with p/x in another slot.
        var oldCatalog = store.Capture().Catalog;
        Assert.Equal(1, oldCatalog.Version);
        var oldX = oldCatalog.Sensors.Single(s => s.Id.Value == "p/x");
        var oldY = oldCatalog.Sensors.Single(s => s.Id.Value == "p/y");
        Assert.Equal(1, store.Capture()[oldX].Raw);

        time.AdvanceSeconds(1);
        sampler.SampleOnce();
        var snapshot = store.Capture();

        Assert.NotSame(oldCatalog, snapshot.Catalog);
        Assert.Equal(1, snapshot[oldX].Raw);
        Assert.False(snapshot[oldY].IsAvailable);
        var newX = snapshot.Catalog.Sensors.Single(s => s.Id.Value == "p/x");
        Assert.Equal(1, snapshot[newX].Raw);
        Assert.Equal(9, snapshot[snapshot.Catalog.Sensors[0]].Raw);
    }

    [Fact]
    public void Concurrent_capture_while_sampling_sees_consistent_frames()
    {
        var time = new FakeTimeProvider();
        var provider = new FakeProvider("p", Info("p", "a"), Info("p", "b"), Info("p", "c"))
        {
            RecordContexts = false,
        };
        var tick = 0.0;
        provider.OnSample = (self, writer, in _) =>
        {
            tick++;
            foreach (var handle in self.Handles)
            {
                writer.Set(handle, tick);
            }

            return SampleStatus.Ok;
        };
        using var sampler = CreateSampler(time, provider);
        var store = new SensorSnapshotStore();
        sampler.AddSink(store);
        sampler.SampleOnce();

        var torn = 0;
        using var done = new ManualResetEventSlim();
        var reader = new Thread(() =>
        {
            while (!done.IsSet)
            {
                var values = store.Capture().Values;
                if (values[0] != values[1] || values[1] != values[2])
                {
                    Interlocked.Increment(ref torn);
                }
            }
        });
        reader.Start();
        for (var i = 0; i < 20_000; i++)
        {
            sampler.SampleOnce();
        }

        done.Set();
        reader.Join();
        Assert.Equal(0, torn);
    }
}
