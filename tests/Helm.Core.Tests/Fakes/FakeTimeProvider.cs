namespace Helm.Core.Tests.Fakes;

/// <summary>
/// Deterministic clock for sampler tests. Time only moves when a test says so, and the timestamp starts far from
/// zero so code that silently assumes "timestamp 0 = start" is caught.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly long _frequency;
    private readonly long _origin;
    private long _timestamp;

    /// <param name="frequency">
    /// Timestamp ticks per second. The default makes one timestamp tick equal one <see cref="TimeSpan"/> tick.
    /// </param>
    public FakeTimeProvider(long frequency = TimeSpan.TicksPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frequency, 1);
        _frequency = frequency;
        _origin = 1_000 * frequency;
        _timestamp = _origin;
    }

    public override long TimestampFrequency => _frequency;

    /// <summary>Time since the provider was created.</summary>
    public TimeSpan Now => TimeSpan.FromTicks(
        (long)((Int128)(Volatile.Read(ref _timestamp) - _origin) * TimeSpan.TicksPerSecond / _frequency));

    public override long GetTimestamp() => Volatile.Read(ref _timestamp);

    public override DateTimeOffset GetUtcNow() => Epoch + Now;

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _timestamp, ToTimestamp(delta));

    /// <summary>Jumps to an absolute time since creation.</summary>
    public void Set(TimeSpan sinceStart) => Volatile.Write(ref _timestamp, _origin + ToTimestamp(sinceStart));

    public void SetSeconds(double seconds) => Set(TimeSpan.FromSeconds(seconds));

    public void AdvanceSeconds(double seconds) => Advance(TimeSpan.FromSeconds(seconds));

    private long ToTimestamp(TimeSpan span) => (long)((Int128)span.Ticks * _frequency / TimeSpan.TicksPerSecond);
}
