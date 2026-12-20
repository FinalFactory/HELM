using Helm.App.DesignData;
using Helm.App.Graphs;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.Tests;

/// <summary>
/// The level-of-detail aggregation behind every time graph. The regression these guard: graphs re-aggregated one
/// column per pixel from a window anchored at "now", so every sample moved buckets between columns and the whole line
/// changed shape although the data did not. Groups aligned to absolute time keep their content and only slide left.
/// </summary>
public sealed class HistoryVerticesTests
{
    private static readonly SensorId Sensor = new("test/value");
    private static readonly DateTimeOffset Now = TestData.Start;

    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, 10)]
    [InlineData(false, 30)]
    [InlineData(true, 30)]
    [InlineData(false, 120)]
    [InlineData(true, 120)]
    public void Recent_background_history_remains_visible_after_returning_to_foreground(bool foreground, int interval)
    {
        var time = new ManualTimeProvider(Now - TimeSpan.FromMinutes(20));
        using var store = new HistoryStore(new HistoryStoreOptions { TimeProvider = time });
        var provider = new BackgroundProvider();
        using var sampler = new SensorSampler([provider], timeProvider: time);
        sampler.AddSink(store);
        store.MinimumResolution = TimeSpan.FromSeconds(interval);
        for (var i = 0; i < 1200 / interval; i++)
        {
            sampler.SampleOnce();
            time.Advance(TimeSpan.FromSeconds(interval));
        }

        if (foreground)
        {
            store.MinimumResolution = TimeSpan.Zero;
            provider.Value = 80;
            sampler.SampleOnce();
        }

        var vertices = new HistoryVertices();
        vertices.Load(store, Sensor, TimeAxis.Default, time.GetUtcNow(), 800);
        var recent = Enumerable.Range(0, vertices.Count).Select(i => vertices[i])
            .Where(v => v.Start >= Now.AddMinutes(-9) && v.Start < Now.AddSeconds(-interval)).ToList();
        Assert.NotEmpty(recent);
        Assert.All(recent, v => Assert.Equal(25, v.Average));
        if (foreground)
        {
            Assert.Equal(80, vertices[^1].Average);
        }

        // No samples for five minutes: no tier can supply measurements there.
        time.Advance(TimeSpan.FromMinutes(5));
        vertices.Load(store, Sensor, TimeAxis.Default, time.GetUtcNow(), 800);
        var outage = Enumerable.Range(0, vertices.Count).Select(i => vertices[i])
            .Where(v => v.Start >= Now.AddMinutes(2) && v.Start < Now.AddMinutes(4)).ToList();
        Assert.NotEmpty(outage);
        Assert.All(outage, v => Assert.True(v.IsGap));
    }

    private sealed class BackgroundProvider : ISensorProvider
    {
        private SensorHandle _handle;
        public double Value { get; set; } = 25;
        public string Name => "test";
        public TimeSpan MinimumInterval => TimeSpan.Zero;
        public void Discover(ISensorRegistrar registrar) =>
            _handle = registrar.AddSensor(new SensorInfo(new ComponentId("test"), "value", "Value", SensorKind.Utilization));
        public SampleStatus Sample(SensorWriter writer, in SampleContext context)
        {
            writer.Set(_handle, Value);
            return SampleStatus.Ok;
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(TimeAxisMode.Logarithmic, 800)]
    [InlineData(TimeAxisMode.Linear, 800)]
    [InlineData(TimeAxisMode.Logarithmic, 1700)]
    public void Data_that_did_not_change_keeps_its_vertices_as_time_passes(TimeAxisMode mode, int width)
    {
        var (store, time) = FullDay(seed: 7);
        using (store)
        {
            var axis = TimeAxis.Default.WithMode(mode);
            var before = new HistoryVertices();
            before.Load(store, Sensor, axis, time.GetUtcNow(), width);
            var start = time.GetUtcNow();

            foreach (var seconds in (int[])[1, 10])
            {
                var after = Advance(store, time, start, seconds, axis, width);
                AssertStable(before, after, axis, start + TimeSpan.FromSeconds(seconds), minimumShare: 0.9);
            }
        }
    }

    [Fact]
    public void Random_data_widths_and_steps_keep_every_unchanged_group_identical()
    {
        var random = new Random(20261011);
        for (var round = 0; round < 4; round++)
        {
            var (store, time) = FullDay(seed: random.Next());
            using (store)
            {
                for (var trial = 0; trial < 6; trial++)
                {
                    var axis = new TimeAxis(TimeSpan.FromHours(24), TimeSpan.FromSeconds(random.Next(5, 120)),
                        random.Next(2) == 0 ? TimeAxisMode.Logarithmic : TimeAxisMode.Linear);
                    var width = random.Next(150, 2000) + random.NextDouble();
                    var start = time.GetUtcNow();
                    var before = new HistoryVertices();
                    before.Load(store, Sensor, axis, start, width);
                    var seconds = random.Next(1, 30);
                    var after = Advance(store, time, start, seconds, axis, width);
                    AssertStable(before, after, axis, start + TimeSpan.FromSeconds(seconds), minimumShare: 0.75);
                }
            }
        }
    }

    [Fact]
    public void Groups_tile_the_axis_without_overlap_and_never_outnumber_the_pixels()
    {
        var (store, time) = FullDay(seed: 3);
        using (store)
        {
            foreach (var mode in (TimeAxisMode[])[TimeAxisMode.Logarithmic, TimeAxisMode.Linear])
            {
                var axis = TimeAxis.Default.WithMode(mode);
                var vertices = new HistoryVertices();
                vertices.Load(store, Sensor, axis, time.GetUtcNow(), 800);

                Assert.InRange(vertices.Count, 300, 800);
                for (var i = 1; i < vertices.Count; i++)
                {
                    Assert.Equal(vertices[i - 1].Start + vertices[i - 1].Length, vertices[i].Start);
                    Assert.True(vertices.X[i] >= vertices.X[i - 1]);
                }

                // The whole span is covered, from the left edge to now.
                Assert.True(vertices[0].Start <= time.GetUtcNow() - axis.Span);
                Assert.True(vertices[^1].Start + vertices[^1].Length > time.GetUtcNow());
            }
        }
    }

    [Fact]
    public void A_full_day_needs_only_a_few_reads()
    {
        var (store, time) = FullDay(seed: 5);
        using (store)
        {
            var vertices = new HistoryVertices();
            vertices.Load(store, Sensor, TimeAxis.Default, time.GetUtcNow(), 800);

            // One read per run of a tier and buffer, instead of one per pixel column as before.
            Assert.InRange(vertices.ReadCalls, 3, 8);
            for (var i = 0; i < vertices.Count; i++)
            {
                Assert.False(vertices[i].IsGap, $"vertex {i} is a gap in a full day of data");
            }
        }
    }

    [Fact]
    public void Vertices_aggregate_min_average_and_max_and_keep_gaps()
    {
        // Two buckets of one second, then a missing one: one group of two and a gap.
        var reader = new FixedReader(
            new HistoryPoint(Now - TimeSpan.FromSeconds(4), 1, 2, 3),
            new HistoryPoint(Now - TimeSpan.FromSeconds(3), 5, 6, 9));
        var vertices = new HistoryVertices();

        vertices.Load(reader, Sensor, new TimeAxis(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30),
            TimeAxisMode.Linear), Now, 4);

        var data = Enumerable.Range(0, vertices.Count).Select(i => vertices[i]).Where(v => !v.IsGap).ToList();
        var group = Assert.Single(data);
        Assert.Equal(1, group.Min);
        Assert.Equal(4, group.Average);
        Assert.Equal(9, group.Max);
        Assert.Equal(9, vertices.Peak);
        Assert.Equal(Now - TimeSpan.FromSeconds(4), group.Start);
        Assert.Equal(TimeSpan.FromSeconds(2), group.Length);
        Assert.Contains(Enumerable.Range(0, vertices.Count), i => vertices[i].IsGap);
    }

    [Fact]
    public void Unknown_sensor_has_no_vertices_and_no_peak()
    {
        var time = new ManualTimeProvider(Now);
        using var session = TestData.Session(time);
        var vertices = new HistoryVertices();

        vertices.Load(session.History, new SensorId("does/not/exist"), TimeAxis.Default, Now, 50);

        Assert.Equal(0, vertices.Count);
        Assert.True(double.IsNaN(vertices.Peak));
        Assert.Equal(-1, vertices.IndexAt(0.5));
    }

    [Fact]
    public void Synthetic_history_fills_the_whole_day()
    {
        var time = new ManualTimeProvider(Now);
        using var session = TestData.Session(time);
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var vertices = new HistoryVertices();

        vertices.Load(session.History, cpu.Id, TimeAxis.Default, Now, 800);

        Assert.True(vertices.Count > 300);
        foreach (var value in vertices.Average)
        {
            Assert.InRange(value, 1, 99);
        }
    }

    [Fact]
    public void A_graph_of_the_past_reads_what_the_coarser_tiers_still_hold()
    {
        // The History page zooms into the past: the fine tiers no longer hold it, the reader answers from coarser
        // ones, and the groups take the buckets that overlap them instead of drawing gaps.
        var (store, time) = FullDay(seed: 9);
        using (store)
        {
            var axis = new TimeAxis(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), TimeAxisMode.Linear);
            var vertices = new HistoryVertices();

            vertices.Load(store, Sensor, axis, time.GetUtcNow() - TimeSpan.FromHours(3), 800);

            Assert.True(vertices.Count > 100);
            for (var i = 0; i < vertices.Count; i++)
            {
                Assert.False(vertices[i].IsGap, $"vertex {i} of the past is a gap");
            }
        }
    }

    [Fact]
    public void Index_at_snaps_to_the_nearest_vertex()
    {
        var time = new ManualTimeProvider(Now);
        using var session = TestData.Session(time);
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!;
        var vertices = new HistoryVertices();
        vertices.Load(session.History, cpu.Id, TimeAxis.Default, Now, 400);

        for (var x = 0.0; x <= 1; x += 0.01)
        {
            var nearest = vertices.IndexAt(x);
            for (var i = 0; i < vertices.Count; i++)
            {
                Assert.True(Math.Abs(vertices.X[nearest] - x) <= Math.Abs(vertices.X[i] - x) + 1e-12);
            }
        }
    }

    [Fact]
    public void Reloading_allocates_nothing()
    {
        var (store, time) = FullDay(seed: 11);
        using (store)
        {
            var vertices = new HistoryVertices();
            vertices.Load(store, Sensor, TimeAxis.Default, time.GetUtcNow(), 800);

            var before = GC.GetAllocatedBytesForCurrentThread();
            vertices.Load(store, Sensor, TimeAxis.Default, time.GetUtcNow() + TimeSpan.FromSeconds(1), 800);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0, allocated);
        }
    }

    /// <summary>
    /// Every vertex of <paramref name="after"/> whose group also exists in <paramref name="before"/> and ended before the
    /// newest group of <paramref name="before"/> (which was still filling) has exactly the same min, average and max,
    /// and sits where the axis puts its fixed centre time. Groups only change where the level of detail changes, so
    /// most of them must match.
    /// </summary>
    private static void AssertStable(HistoryVertices before, HistoryVertices after, TimeAxis axis,
        DateTimeOffset nowAfter, double minimumShare)
    {
        var groups = new Dictionary<(DateTimeOffset, TimeSpan), int>();
        for (var i = 0; i < before.Count; i++)
        {
            groups[(before[i].Start, before[i].Length)] = i;
        }

        var newestBefore = before[^1].Start;
        int candidates = 0, matched = 0;
        for (var i = 0; i < after.Count; i++)
        {
            var vertex = after[i];
            if (vertex.Start + vertex.Length > newestBefore)
            {
                continue;
            }

            candidates++;
            if (!groups.TryGetValue((vertex.Start, vertex.Length), out var j))
            {
                continue;
            }

            matched++;
            var old = before[j];
            Assert.Equal(old.Min, vertex.Min);
            Assert.Equal(old.Average, vertex.Average);
            Assert.Equal(old.Max, vertex.Max);
            Assert.Equal(old.Time, vertex.Time);
            Assert.Equal(axis.ToX((nowAfter - vertex.Time).TotalSeconds), vertex.X, 12);
        }

        Assert.True(candidates > 100, $"{candidates} vertices to compare");
        Assert.True(matched >= candidates * minimumShare, $"only {matched} of {candidates} groups survived");
    }

    /// <summary>Moves the clock on, records the new seconds (they land in the newest groups only) and reloads.</summary>
    private static HistoryVertices Advance(HistoryStore store, ManualTimeProvider time, DateTimeOffset start,
        int seconds, TimeAxis axis, double width)
    {
        while (time.GetUtcNow() < start + TimeSpan.FromSeconds(seconds))
        {
            time.Advance(TimeSpan.FromSeconds(1));
            store.Record(time.GetUtcNow(), [Sensor], [50]);
        }

        var vertices = new HistoryVertices();
        vertices.Load(store, Sensor, axis, start + TimeSpan.FromSeconds(seconds), width);
        return vertices;
    }

    /// <summary>A real store holding a day of random samples, one per second, ending at <see cref="Now"/>.</summary>
    private static (HistoryStore Store, ManualTimeProvider Time) FullDay(int seed)
    {
        var time = new ManualTimeProvider(Now - TimeSpan.FromDays(1));
        var store = new HistoryStore(new HistoryStoreOptions { TimeProvider = time });
        var random = new Random(seed);
        Span<double> value = stackalloc double[1];
        for (var i = 0; i < 86_400; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            value[0] = random.NextDouble() * 100;
            store.Record(time.GetUtcNow(), [Sensor], value);
        }

        return (store, time);
    }

    /// <summary>One-second buckets: the given ones, every other bucket in range a gap.</summary>
    private sealed class FixedReader(params HistoryPoint[] points) : IHistoryReader
    {
        public IReadOnlyList<HistoryTier> Tiers { get; } = [new(TimeSpan.FromSeconds(1), 600)];

        public int Read(SensorId sensor, DateTimeOffset oldest, DateTimeOffset newest, TimeSpan resolution,
            Span<HistoryPoint> destination)
        {
            var written = 0;
            var first = HistorySegments.FloorDiv(HistorySegments.ToEpochTicks(oldest), TimeSpan.TicksPerSecond);
            var last = HistorySegments.FloorDiv(HistorySegments.ToEpochTicks(newest), TimeSpan.TicksPerSecond);
            for (var n = first; n <= last && written < destination.Length; n++)
            {
                var time = HistorySegments.ToTime(n * TimeSpan.TicksPerSecond);
                var match = Array.FindIndex(points, p => p.Time == time);
                destination[written++] = match >= 0 ? points[match] : new HistoryPoint(time, double.NaN, double.NaN, double.NaN);
            }

            return written;
        }

        public (DateTimeOffset Oldest, DateTimeOffset Newest)? GetRange(SensorId sensor) => null;

        public bool Contains(SensorId sensor) => true;
    }
}
