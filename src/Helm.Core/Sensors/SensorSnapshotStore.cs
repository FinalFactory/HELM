namespace Helm.Core.Sensors;

/// <summary>
/// Keeps the latest values for readers on other threads (the UI). Copies the frame into its own buffer on the
/// sampling thread; readers take a consistent <see cref="SensorSnapshot"/> under a short lock.
/// </summary>
public sealed class SensorSnapshotStore : ISampleSink
{
    private readonly Lock _lock = new();
    private SensorCatalog _catalog = SensorCatalog.Empty;
    private double[] _values = [];
    private DateTimeOffset _time;
    private long _sequence;
    private SensorSnapshot? _captured;

    /// <summary>
    /// Raised on the sampling thread after new values were stored. UI code marshals to its own thread and
    /// redraws; there is no polling loop.
    /// </summary>
    public event Action? Updated;

    public void OnSample(in SampleFrame frame)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_catalog, frame.Catalog))
            {
                _catalog = frame.Catalog;
                _values = new double[frame.Values.Length];
            }

            frame.Values.CopyTo(_values);
            _time = frame.Time;
            _sequence = frame.Sequence;
            _captured = null;
        }

        Updated?.Invoke();
    }

    /// <summary>
    /// Copies the latest values into an immutable snapshot. Until the next frame every caller gets the same instance,
    /// so reading <c>Latest</c> several times per frame (views, the collector's dispatcher) copies once, and a frame
    /// nobody reads costs no copy at all.
    /// </summary>
    public SensorSnapshot Capture()
    {
        lock (_lock)
        {
            return _captured ??= new SensorSnapshot(_catalog, [.. _values], _time, _sequence);
        }
    }

    /// <summary>Reads one value without copying the rest.</summary>
    public SensorValue Get(SensorId id)
    {
        lock (_lock)
        {
            return _catalog.TryGetSensor(id, out var sensor) ? new SensorValue(_values[sensor.Index]) : SensorValue.Unavailable;
        }
    }
}

/// <summary>Immutable copy of one frame, safe to keep and share.</summary>
public sealed class SensorSnapshot
{
    private readonly double[] _values;

    internal SensorSnapshot(SensorCatalog catalog, double[] values, DateTimeOffset time, long sequence)
    {
        Catalog = catalog;
        _values = values;
        Time = time;
        Sequence = sequence;
    }

    public SensorCatalog Catalog { get; }
    public DateTimeOffset Time { get; }
    public long Sequence { get; }
    public ReadOnlySpan<double> Values => _values;

    public SensorValue this[SensorDescriptor sensor] =>
        sensor.Index < _values.Length && ReferenceEquals(Catalog.Sensors[sensor.Index], sensor)
            ? new SensorValue(_values[sensor.Index])
            : Get(sensor.Id);

    public SensorValue Get(SensorId id) =>
        Catalog.TryGetSensor(id, out var sensor) ? new SensorValue(_values[sensor.Index]) : SensorValue.Unavailable;

    /// <summary>Value of the first sensor with the role, or unavailable.</summary>
    public SensorValue Get(SensorRole role) =>
        Catalog.FindFirst(role) is { } sensor ? new SensorValue(_values[sensor.Index]) : SensorValue.Unavailable;
}
