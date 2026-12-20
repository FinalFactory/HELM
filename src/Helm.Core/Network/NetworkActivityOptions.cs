using Helm.Core.History;
using Helm.Core.Processes;

namespace Helm.Core.Network;

/// <summary>Configuration of a <see cref="NetworkActivityRecorder"/>. Changing tiers or the size cap starts a new traffic file.</summary>
public sealed class NetworkActivityOptions
{
    /// <summary>File name of the per-application traffic history next to the sensor history.</summary>
    public const string DefaultFileName = "network-activity.bin";

    /// <summary>
    /// Default cap of the traffic file: 8 MiB. One application costs about 57 KiB at the default tiers (received and
    /// sent), so about 140 applications keep their traffic; the one seen longest ago makes room for a new one.
    /// </summary>
    public const long DefaultMaxFileBytes = 8L << 20;

    /// <summary>
    /// Default cap of the connection log. At the cap the 10 % seen longest ago are dropped. An entry costs about
    /// 150 bytes in memory and 40–60 bytes in the file, so a full log is about 1.5 MiB in memory and under 1 MiB on disk.
    /// </summary>
    public const int DefaultMaxConnections = 10_000;

    /// <summary>
    /// Traffic history file; the connection log and the application names are kept next to it
    /// (<see cref="LogPath"/>). Null keeps everything in memory.
    /// </summary>
    public string? FilePath { get; init; }

    /// <summary>Tiers of the traffic history, finest first (the process history's tiers by default).</summary>
    public IReadOnlyList<HistoryTier> Tiers { get; init; } = ProcessHistoryOptions.DefaultTiers;

    /// <summary>Size of the traffic history in memory and on disk; never grows.</summary>
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    /// <summary>Most entries in the connection log.</summary>
    public int MaxConnections { get; init; } = DefaultMaxConnections;

    /// <summary>Clock for scan times and reads. Null = system clock.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>The connection log and name map that belong to a traffic file.</summary>
    public static string LogPath(string filePath) => Path.ChangeExtension(filePath, ".connections");
}
