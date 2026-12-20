namespace Helm.Core.Sensors;

/// <summary>
/// The one contract every sensor backend implements: platform backends, vendor libraries (NVML, …) and
/// platform-specific extras alike. Core code never talks to the OS; it only drives providers.
/// </summary>
/// <remarks>
/// <para>
/// Threading: <see cref="Discover"/>, <see cref="Sample"/> and <see cref="IDisposable.Dispose"/> are always
/// called from the single sampling thread, never concurrently. Providers need no locking for their own state.
/// </para>
/// <para>
/// Performance: <see cref="Sample"/> runs every tick for the lifetime of the collector. It should not allocate:
/// keep file handles and buffers open, parse bytes in place, and cache everything discovered in
/// <see cref="Discover"/>.
/// </para>
/// </remarks>
public interface ISensorProvider : IDisposable
{
    /// <summary>Short stable name for diagnostics, for example <c>linux.hwmon</c> or <c>nvml</c>.</summary>
    string Name { get; }

    /// <summary>
    /// The provider is sampled at most this often. <see cref="TimeSpan.Zero"/> means every tick.
    /// Slow sources (SMART, battery) use longer intervals; their values stay in the frame between samples.
    /// </summary>
    TimeSpan MinimumInterval { get; }

    /// <summary>
    /// Declares components and sensors. Called once at start, again after <see cref="Sample"/> returns
    /// <see cref="SampleStatus.TopologyChanged"/>, and when a faulted provider is retried. Every call starts
    /// from scratch: handles from earlier calls become invalid.
    /// </summary>
    void Discover(ISensorRegistrar registrar);

    /// <summary>
    /// Reads current values into <paramref name="writer"/>. Every slot starts unavailable, so a sensor
    /// that is not written this time shows as "not available", never as a stale or invented value.
    /// </summary>
    /// <returns>
    /// <see cref="SampleStatus.Failed"/> when nothing could be read; the engine shows the provider as failing
    /// and faults it after repeated failures. Exceptions are treated the same way.
    /// </returns>
    SampleStatus Sample(SensorWriter writer, in SampleContext context);
}

public enum SampleStatus : byte
{
    Ok,

    /// <summary>
    /// The set of sensors changed (device added or removed). Nothing written in this call is kept, and the provider
    /// must not have advanced its delta state (previous counters) in it: the engine calls
    /// <see cref="ISensorProvider.Discover"/> and then <see cref="ISensorProvider.Sample"/> again in the same tick,
    /// with the timing of the last successful sample, so devices that stayed keep valid rates. Providers keep
    /// per-device state across <see cref="ISensorProvider.Discover"/> keyed by a stable device key.
    /// </summary>
    TopologyChanged,

    /// <summary>Nothing usable could be read this time.</summary>
    Failed,
}

/// <summary>Receives a provider's declarations during <see cref="ISensorProvider.Discover"/>.</summary>
public interface ISensorRegistrar
{
    /// <summary>
    /// Declares a component. Declaring an id that another provider already declared is allowed and merges
    /// the properties; the first declaration's kind, name and parent win.
    /// </summary>
    void AddComponent(in ComponentInfo component);

    /// <summary>Declares a sensor and returns the handle to write its value with.</summary>
    /// <exception cref="ArgumentException">The provider already declared a sensor with the same id.</exception>
    SensorHandle AddSensor(in SensorInfo sensor);

    /// <summary>
    /// Explains why something is not offered ("fan 3 reads EIO", "no permission for energy counters"). Shown with the
    /// provider's status; replaced by the next discovery.
    /// </summary>
    void AddDiagnostic(string message);
}

/// <summary>A provider's reference to one of its own sensors. Valid until the next discovery.</summary>
public readonly struct SensorHandle : IEquatable<SensorHandle>
{
    // Stored one-based so default(SensorHandle) is invalid and fails loudly instead of aliasing slot 0.
    private readonly int _slotPlusOne;

    internal SensorHandle(int slot) => _slotPlusOne = slot + 1;

    internal int Slot => _slotPlusOne - 1;

    public bool IsValid => _slotPlusOne > 0;

    public bool Equals(SensorHandle other) => _slotPlusOne == other._slotPlusOne;
    public override bool Equals(object? obj) => obj is SensorHandle other && Equals(other);
    public override int GetHashCode() => _slotPlusOne;
    public static bool operator ==(SensorHandle left, SensorHandle right) => left.Equals(right);
    public static bool operator !=(SensorHandle left, SensorHandle right) => !left.Equals(right);
}

/// <summary>Write access to one provider's value slots for one sample.</summary>
public readonly ref struct SensorWriter
{
    private readonly Span<double> _values;
    private readonly ReadOnlySpan<bool> _active;

    internal SensorWriter(Span<double> values, ReadOnlySpan<bool> active)
    {
        _values = values;
        _active = active;
    }

    /// <summary>
    /// Whether anyone needs this sensor right now. Cheap providers can ignore this; expensive ones should
    /// skip work for inactive sensors. Writing an inactive sensor is allowed.
    /// </summary>
    public bool IsActive(SensorHandle sensor) => _active[sensor.Slot];

    /// <summary>Writes a value. NaN and infinities are stored as "not available".</summary>
    public void Set(SensorHandle sensor, double value) =>
        _values[sensor.Slot] = double.IsFinite(value) ? value : double.NaN;

    public void SetUnavailable(SensorHandle sensor) => _values[sensor.Slot] = double.NaN;
}

/// <summary>Timing information for one call to <see cref="ISensorProvider.Sample"/>.</summary>
public readonly struct SampleContext
{
    internal SampleContext(long timestamp, TimeSpan elapsed, bool isFirstSample)
    {
        Timestamp = timestamp;
        Elapsed = elapsed;
        IsFirstSample = isFirstSample;
    }

    /// <summary>Monotonic timestamp of this tick, from the engine's <see cref="TimeProvider"/>.</summary>
    public long Timestamp { get; }

    /// <summary>Time since this provider's previous successful sample; zero when <see cref="IsFirstSample"/>.</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>
    /// True for the first sample after the first discovery, after a failure or fault retry, or after the provider was
    /// idle. Not set after a topology change: devices that stayed keep their state.
    /// Providers that compute deltas must discard their previous counter state and only prime it.
    /// </summary>
    public bool IsFirstSample { get; }

    /// <summary>Creates a context outside the engine, for tests and tools that drive a provider directly.</summary>
    public static SampleContext Create(long timestamp, TimeSpan elapsed, bool isFirstSample) =>
        new(timestamp, elapsed, isFirstSample);
}
