using Helm.Core.Sensors;

namespace Helm.Core.Tests.Fakes;

/// <summary>A copy of one frame, taken inside <see cref="ISampleSink.OnSample"/>.</summary>
internal sealed record FrameRecord(SensorCatalog Catalog, double[] Values, long Timestamp, DateTimeOffset Time,
    long Sequence)
{
    public double Get(string id) =>
        Catalog.TryGetSensor(new SensorId(id), out var sensor) ? Values[sensor.Index] : double.NaN;

    public bool Has(string id) => Catalog.TryGetSensor(new SensorId(id), out _);
}

/// <summary>Records a copy of every frame.</summary>
internal sealed class RecordingSink : ISampleSink
{
    private readonly Lock _lock = new();
    private readonly List<FrameRecord> _frames = [];

    public IReadOnlyList<FrameRecord> Frames
    {
        get
        {
            lock (_lock)
            {
                return [.. _frames];
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _frames.Count;
            }
        }
    }

    public FrameRecord Last => Frames[^1];

    public void OnSample(in SampleFrame frame)
    {
        var record = new FrameRecord(frame.Catalog, frame.Values.ToArray(), frame.Timestamp, frame.Time,
            frame.Sequence);
        lock (_lock)
        {
            _frames.Add(record);
        }
    }
}

/// <summary>Counts frames without allocating.</summary>
internal sealed class CountingSink : ISampleSink
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void OnSample(in SampleFrame frame) => Interlocked.Increment(ref _count);
}

internal sealed class ThrowingSink : ISampleSink
{
    public int Calls { get; private set; }

    public void OnSample(in SampleFrame frame)
    {
        Calls++;
        throw new InvalidOperationException("sink failed");
    }
}

/// <summary>Runs an arbitrary action per frame (for reentrancy and engine tests).</summary>
internal sealed class ActionSink(Action action) : ISampleSink
{
    public void OnSample(in SampleFrame frame) => action();
}
