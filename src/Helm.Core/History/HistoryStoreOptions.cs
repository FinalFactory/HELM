namespace Helm.Core.History;

/// <summary>Configuration of a <see cref="HistoryStore"/>. Changing tiers or the size cap starts a new file.</summary>
public sealed class HistoryStoreOptions
{
    /// <summary>Spec section 5: 1 s × 600 (10 min), 10 s × 720 (2 h), 2 min × 720 (24 h).</summary>
    public static IReadOnlyList<HistoryTier> DefaultTiers { get; } =
    [
        new(TimeSpan.FromSeconds(1), 600),
        new(TimeSpan.FromSeconds(10), 720),
        new(TimeSpan.FromMinutes(2), 720),
    ];

    /// <summary>Default cap: 32 MiB, room for 817 sensors at the default tiers (about 40 KiB per sensor).</summary>
    public const long DefaultMaxFileBytes = 32L << 20;

    /// <summary>
    /// History file. Null keeps history in memory only (tests, "with UI only" mode); it is lost on dispose.
    /// </summary>
    public string? FilePath { get; init; }

    /// <summary>
    /// Tiers from finest to coarsest. Resolutions must be whole seconds and strictly increasing; at most
    /// <see cref="HistoryStore.MaxTiers"/> tiers.
    /// </summary>
    public IReadOnlyList<HistoryTier> Tiers { get; init; } = DefaultTiers;

    /// <summary>
    /// Size of the store, in memory and on disk. The file is created at the size of as many whole sensors as fit, and
    /// never grows; the number of sensors kept is derived from it (see <see cref="HistoryStore.SensorCapacity"/>).
    /// </summary>
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    /// <summary>Clock for "now" when reading (which buckets each tier still covers). Null = system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }
}
