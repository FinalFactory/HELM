namespace Helm.Core.Sensors;

/// <summary>
/// The values of one tick, valid only during <see cref="ISampleSink.OnSample"/>. Sinks copy what they keep;
/// the engine reuses the underlying buffer, which is why sampling allocates nothing per tick.
/// </summary>
public readonly ref struct SampleFrame
{
    internal SampleFrame(SensorCatalog catalog, ReadOnlySpan<double> values, long timestamp, DateTimeOffset time,
        long sequence)
    {
        Catalog = catalog;
        Values = values;
        Timestamp = timestamp;
        Time = time;
        Sequence = sequence;
    }

    /// <summary>Describes <see cref="Values"/>: <c>Values[d.Index]</c> belongs to descriptor <c>d</c>.</summary>
    public SensorCatalog Catalog { get; }

    /// <summary>One value per sensor in catalog order; NaN means not available.</summary>
    public ReadOnlySpan<double> Values { get; }

    /// <summary>Monotonic timestamp from the engine's <see cref="TimeProvider"/>.</summary>
    public long Timestamp { get; }

    /// <summary>Wall-clock time of the tick, for history.</summary>
    public DateTimeOffset Time { get; }

    /// <summary>Tick counter, starting at 1.</summary>
    public long Sequence { get; }

    /// <summary>
    /// Value of <paramref name="sensor"/>. A descriptor from another catalog version is resolved by id, so it never
    /// reads a different sensor's slot.
    /// </summary>
    public SensorValue this[SensorDescriptor sensor]
    {
        get
        {
            ArgumentNullException.ThrowIfNull(sensor);
            return sensor.Index < Values.Length && ReferenceEquals(Catalog.Sensors[sensor.Index], sensor)
                ? new SensorValue(Values[sensor.Index])
                : Get(sensor.Id);
        }
    }

    public SensorValue Get(SensorId id) =>
        Catalog.TryGetSensor(id, out var sensor) ? new SensorValue(Values[sensor.Index]) : SensorValue.Unavailable;
}

/// <summary>
/// Consumer of sampled values (history store, alert evaluator, UI snapshot). Called synchronously on the
/// sampling thread after every tick, so implementations must be fast and must not block.
/// </summary>
public interface ISampleSink
{
    void OnSample(in SampleFrame frame);
}
