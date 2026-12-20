namespace Helm.Core.Sensors;

public enum ProviderState : byte
{
    /// <summary>Discovered, not sampled yet.</summary>
    Pending,

    /// <summary>Sampling normally.</summary>
    Active,

    /// <summary>All its sensors are on-demand and nobody requests them, so it is not sampled.</summary>
    Idle,

    /// <summary>Recent samples failed; it is still sampled.</summary>
    Failing,

    /// <summary>Failed repeatedly or could not discover; retried after a delay.</summary>
    Faulted,
}

/// <summary>Health and self-accounting of one provider, for the status bar and diagnostics view.</summary>
public sealed record ProviderStatus(
    string Name,
    ProviderState State,
    int SensorCount,
    int ConsecutiveFailures,
    string? LastError,
    long SampleCount,
    TimeSpan LastSampleDuration,
    TimeSpan AverageSampleDuration,
    IReadOnlyList<string> Diagnostics);

/// <summary>Self-accounting of the sampler as a whole.</summary>
public sealed record SamplerStatistics(
    long TickCount,
    TimeSpan LastTickDuration,
    TimeSpan AverageTickDuration,
    int CatalogVersion,
    int SensorCount,
    string? LastSinkError);
