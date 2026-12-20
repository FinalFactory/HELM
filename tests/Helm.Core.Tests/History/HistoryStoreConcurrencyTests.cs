using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;

namespace Helm.Core.Tests.History;

public sealed class HistoryStoreConcurrencyTests
{
    [Fact]
    public void Readers_never_see_torn_buckets_while_the_writer_runs()
    {
        const int sensors = 50;
        var time = new FakeTimeProvider();
        using var h = new HistoryHarness(time: time);
        h.SetSensors([.. Enumerable.Range(0, sensors).Select(static i => $"s{i}")]);
        var values = new double[sensors];
        var stop = 0;
        var ticks = 0;
        Exception? failure = null;

        // Value = whole seconds since start, so every bucket must satisfy start <= min <= avg <= max < start + 2 min.
        // A torn read (the key of a new bucket with values of the slot's previous owner, or half-updated values)
        // breaks that.
        var writer = new Thread(() =>
        {
            for (var second = 0; Volatile.Read(ref stop) == 0; second++)
            {
                Array.Fill(values, second);
                h.Sample(values);
                time.AdvanceSeconds(1);
                ticks++;
            }
        });

        var readers = Enumerable.Range(0, 3).Select(r => new Thread(() =>
        {
            try
            {
                var buffer = new HistoryPoint[4096];
                for (var i = 0; Volatile.Read(ref stop) == 0; i++)
                {
                    var id = new SensorId($"s{(i + r) % sensors}");
                    var now = time.GetUtcNow();
                    var count = h.Store.Read(id, now.AddHours(-2), now, TimeSpan.FromSeconds(1), buffer);
                    CheckPoints(buffer.AsSpan(0, count));
                    _ = h.Store.GetRange(id);
                }
            }
            catch (Exception e)
            {
                Volatile.Write(ref failure, e);
                Volatile.Write(ref stop, 1);
            }
        })).ToArray();

        writer.Start();
        foreach (var reader in readers)
        {
            reader.Start();
        }

        Thread.Sleep(TimeSpan.FromSeconds(1.5));
        Volatile.Write(ref stop, 1);
        writer.Join();
        foreach (var reader in readers)
        {
            reader.Join();
        }

        Assert.Null(failure);
        Assert.True(ticks > 1000, $"Writer only did {ticks} ticks.");
    }

    private static void CheckPoints(ReadOnlySpan<HistoryPoint> points)
    {
        var previous = DateTimeOffset.MinValue;
        foreach (var point in points)
        {
            if (point.Time <= previous)
            {
                throw new InvalidOperationException($"Points out of order at {point.Time:O}.");
            }

            previous = point.Time;
            if (point.IsGap)
            {
                continue;
            }

            var start = (point.Time - FakeTimeProvider.Epoch).TotalSeconds;
            if (!(start <= point.Min && point.Min <= point.Average && point.Average <= point.Max &&
                  point.Max < start + 120))
            {
                throw new InvalidOperationException(
                    $"Torn bucket at {start} s: {point.Min} / {point.Average} / {point.Max}.");
            }
        }
    }
}
