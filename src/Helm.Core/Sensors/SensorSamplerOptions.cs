namespace Helm.Core.Sensors;

public sealed class SensorSamplerOptions
{
    /// <summary>A provider that fails this many samples in a row is faulted.</summary>
    public int MaxConsecutiveFailures { get; init; } = 3;

    /// <summary>
    /// How long a faulted provider rests before it is discovered again. Doubles with every fault in a row, up to
    /// <see cref="MaxFaultRetryDelay"/>; a successful sample resets it.
    /// </summary>
    public TimeSpan FaultRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Upper bound of the fault retry backoff.</summary>
    public TimeSpan MaxFaultRetryDelay { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A provider with a <see cref="ISensorProvider.MinimumInterval"/> counts as due when this share of the
    /// interval has passed, so tick jitter does not push it to the next tick. 0.9 = 10 % tolerance.
    /// </summary>
    public double DueTolerance { get; init; } = 0.9;
}
