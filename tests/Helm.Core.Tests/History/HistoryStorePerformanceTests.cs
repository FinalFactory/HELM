using System.Diagnostics;
using Helm.Core.History;
using Helm.Core.Sensors;
using Xunit.Abstractions;

namespace Helm.Core.Tests.History;

/// <summary>
/// Allocation and cost of the hot paths (AGENTS.md goal 2). Allocations are measured with the per-thread counter,
/// which tests on other threads do not affect. Timings are reported, not asserted.
/// </summary>
public sealed class HistoryStorePerformanceTests(ITestOutputHelper output)
{
    private const int Sensors = 300;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void On_sample_allocates_nothing_after_warm_up(bool fileBacked)
    {
        using var file = new TempHistoryFile();
        using var h = CreateWithSensors(fileBacked ? file.Path : null);
        var values = SensorValues();

        Tick(h, values, 200);

        // Up to three windows of 1,000 ticks. A per-tick allocation shows up in every window; a one-off runtime event
        // on this thread (seen once in a cold full-suite run with a file-backed store, not reproducible since) can
        // only spoil one, so the best window must be exactly zero.
        var windows = new List<long>(3);
        for (var attempt = 0; attempt < 3 && (windows.Count == 0 || windows[^1] != 0); attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Tick(h, values, 1000);
            windows.Add(GC.GetAllocatedBytesForCurrentThread() - before);
        }

        output.WriteLine($"Allocated bytes per 1,000 ticks: {string.Join(", ", windows)}");
        Assert.Equal(0, windows.Min());
        Assert.True(h.Store.Contains(new SensorId("s299")));
    }

    [Fact]
    public void Read_get_range_and_contains_allocate_nothing()
    {
        using var h = CreateWithSensors(null);
        var values = SensorValues();
        Tick(h, values, 1000);
        var buffer = new HistoryPoint[4096];
        var id = new SensorId("s7");
        var now = h.Now;
        _ = h.Store.Read(id, now.AddDays(-1), now, TimeSpan.FromSeconds(1), buffer);
        _ = h.Store.GetRange(id);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var count = h.Store.Read(id, now.AddDays(-1), now, TimeSpan.FromSeconds(1), buffer);
        var range = h.Store.GetRange(id);
        var contains = h.Store.Contains(id);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.True(count > 600);
        Assert.NotNull(range);
        Assert.True(contains);
    }

    [Fact]
    public void Measurement_detects_allocations()
    {
        // Proves the zero results above are real measurements.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var array = new double[Sensors];
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated >= Sensors * sizeof(double), $"Measured {allocated} bytes for {array.Length} doubles.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Report_on_sample_and_read_cost_for_300_sensors(bool fileBacked)
    {
        using var file = new TempHistoryFile();
        using var h = CreateWithSensors(fileBacked ? file.Path : null);
        var values = SensorValues();
        Tick(h, values, 2000);

        const int ticks = 20_000;
        var watch = Stopwatch.StartNew();
        Tick(h, values, ticks);
        watch.Stop();
        var perTick = watch.Elapsed.TotalNanoseconds / ticks;

        var buffer = new HistoryPoint[4096];
        var now = h.Now;
        var count = 0;
        const int reads = 2000;
        watch.Restart();
        for (var i = 0; i < reads; i++)
        {
            count = h.Store.Read(new SensorId($"s{i % Sensors}"), now.AddDays(-1), now, TimeSpan.FromSeconds(1),
                buffer);
        }

        watch.Stop();
        var perRead = watch.Elapsed.TotalNanoseconds / reads;

        output.WriteLine(
            $"{(fileBacked ? "file" : "memory")}: OnSample {Sensors} sensors × 3 tiers: {perTick:F0} ns/tick " +
            $"({perTick / Sensors:F1} ns/sensor); Read 24 h ({count} points): {perRead / 1000:F1} µs; " +
            $"capacity {h.Store.SensorCapacity} sensors, file {h.Store.FileBytes} bytes, " +
            $"{HistoryLayout.BytesPerSensor(HistoryStoreOptions.DefaultTiers)} bytes/sensor");
        Assert.True(perTick > 0);
    }

    [Fact]
    public void Report_seqlock_versus_lock_cost_per_tick()
    {
        // What the writer pays per tick for reader consistency: the seqlock's two interlocked increments, versus an
        // uncontended Lock that readers would also have to take (and could then block the sampling thread).
        const int iterations = 1_000_000;
        var sequence = 0;
        var gate = new Lock();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            Interlocked.Increment(ref sequence);
            Interlocked.Increment(ref sequence);
        }

        var seqlock = watch.Elapsed.TotalNanoseconds / iterations;
        watch.Restart();
        for (var i = 0; i < iterations; i++)
        {
            lock (gate)
            {
                sequence++;
            }
        }

        var locked = watch.Elapsed.TotalNanoseconds / iterations;
        output.WriteLine($"Per tick: seqlock {seqlock:F1} ns, uncontended Lock {locked:F1} ns");
        Assert.Equal(iterations * 3, sequence);
    }

    private static HistoryHarness CreateWithSensors(string? path)
    {
        var h = new HistoryHarness(path);
        h.SetSensors([.. Enumerable.Range(0, Sensors).Select(static i => $"s{i}")]);
        return h;
    }

    private static double[] SensorValues() => [.. Enumerable.Range(0, Sensors).Select(static i => i * 1.5)];

    private static void Tick(HistoryHarness h, double[] values, int count)
    {
        for (var i = 0; i < count; i++)
        {
            values[i % values.Length] += 1;
            h.Sample(values);
            h.Time.AdvanceSeconds(1);
        }
    }
}
