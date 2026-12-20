using Helm.Core.History;

namespace Helm.Core.Processes;

/// <summary>Configuration of a <see cref="ProcessHistory"/>. Changing tiers or the size cap starts a new file.</summary>
public sealed class ProcessHistoryOptions
{
    /// <summary>File name of the process history next to the sensor history.</summary>
    public const string DefaultFileName = "process-history.bin";

    /// <summary>
    /// Default cap: 8 MiB. At the default tiers one group costs about 57 KiB (CPU and memory, ~28 KiB each), so the
    /// file keeps about 140 applications; the one seen longest ago makes room for a new one.
    /// </summary>
    public const long DefaultMaxFileBytes = 8L << 20;

    /// <summary>
    /// 10 s × 720 (2 h) and 2 min × 720 (24 h): processes are read every 2 s at the fastest, so a 1 s tier would stay
    /// mostly empty and only cost space.
    /// </summary>
    public static IReadOnlyList<HistoryTier> DefaultTiers { get; } =
    [
        new(TimeSpan.FromSeconds(10), 720),
        new(TimeSpan.FromMinutes(2), 720),
    ];

    /// <summary>
    /// History file; the name map is kept next to it with the extension <c>.names</c>. Null keeps everything in
    /// memory (tests, "with UI only" mode).
    /// </summary>
    public string? FilePath { get; init; }

    /// <summary>Tiers from finest to coarsest, with the rules of <see cref="HistoryStoreOptions.Tiers"/>.</summary>
    public IReadOnlyList<HistoryTier> Tiers { get; init; } = DefaultTiers;

    /// <summary>Size of the store in memory and on disk; never grows.</summary>
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    /// <summary>Clock for "now" when reading. Null = system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Initial <see cref="ProcessHistory.TopN"/>.</summary>
    public int TopN { get; init; } = 10;

    /// <summary>Initial <see cref="ProcessHistory.BackgroundThresholdPercent"/>.</summary>
    public double BackgroundThresholdPercent { get; init; } = 5;

    /// <summary>
    /// Finest resolution worth keeping: processes are read every 2 s at the fastest (the default process interval).
    /// Fixed rather than taken from the interval setting, so changing that setting never starts the file over.
    /// </summary>
    public static TimeSpan MinimumResolution { get; } = TimeSpan.FromSeconds(2);

    /// <summary>The sensor history's tiers without those finer than <see cref="MinimumResolution"/>.</summary>
    public static IReadOnlyList<HistoryTier> TiersFor(IReadOnlyList<HistoryTier> sensorTiers) =>
        TiersFor(sensorTiers, MinimumResolution);

    /// <summary>
    /// The tiers of the sensor history that make sense for processes read every <paramref name="processInterval"/>:
    /// tiers finer than the interval are dropped (their buckets would stay mostly empty), but the coarsest is always
    /// kept, so process history reaches back as far as sensor history.
    /// </summary>
    public static IReadOnlyList<HistoryTier> TiersFor(IReadOnlyList<HistoryTier> sensorTiers, TimeSpan processInterval)
    {
        ArgumentNullException.ThrowIfNull(sensorTiers);
        if (sensorTiers.Count == 0)
        {
            return DefaultTiers;
        }

        var tiers = new List<HistoryTier>(sensorTiers.Count);
        for (var t = 0; t < sensorTiers.Count; t++)
        {
            if (sensorTiers[t].Resolution >= processInterval || t == sensorTiers.Count - 1)
            {
                tiers.Add(sensorTiers[t]);
            }
        }

        return tiers;
    }

    /// <summary>The name map that belongs to a history file.</summary>
    public static string NamesPath(string filePath) => Path.ChangeExtension(filePath, ".names");
}
