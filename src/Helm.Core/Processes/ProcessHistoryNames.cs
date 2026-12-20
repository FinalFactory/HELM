using System.Text;
using Helm.Core.Sensors;

namespace Helm.Core.Processes;

/// <summary>One application group known to the process history: its key, display name and history ids.</summary>
/// <param name="GroupKey">Application group (<see cref="ProcessInfo.GroupKey"/>).</param>
/// <param name="Name">Display name.</param>
/// <param name="BaseId">Id prefix in the store, <c>proc/&lt;hash&gt;</c>.</param>
internal sealed record ProcessHistoryGroup(string GroupKey, string Name, string BaseId)
{
    public SensorId Cpu { get; } = new(BaseId + "/cpu");

    public SensorId Memory { get; } = new(BaseId + "/memory");

    public SensorId IdOf(ProcessMetric metric) => metric == ProcessMetric.Memory ? Memory : Cpu;

    /// <summary>
    /// Store id prefix for a group key: FNV-1a 64 over its UTF-16 code units, so the id is short (group keys are
    /// paths, often longer than a directory entry), stable across runs and identical on every platform.
    /// </summary>
    /// <param name="groupKey">The application group.</param>
    /// <param name="attempt">0, or the number of earlier ids that collided with another key.</param>
    /// <param name="prefix">Store namespace: <c>proc</c> for the process history, <c>net</c> for network activity.</param>
    public static string HashId(string groupKey, int attempt, string prefix = "proc")
    {
        var hash = 14695981039346656037UL;
        foreach (var c in groupKey)
        {
            hash = (hash ^ c) * 1099511628211UL;
        }

        return attempt == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{prefix}/{hash:x16}")
            : string.Create(CultureInfo.InvariantCulture, $"{prefix}/{hash:x16}-{attempt}");
    }
}

/// <summary>
/// The group key → name map persisted next to the process history file, so a restart can still name the groups in
/// the history. Binary, little-endian: <c>"HELMPNAM"</c>, version, count, then per group three length-prefixed UTF-8
/// strings (base id, group key, name). Written to a temporary file and moved over the old one, so a crash never
/// leaves half a map.
/// </summary>
internal static class ProcessHistoryNames
{
    private const ulong Magic = 0x4D414E504D4C4548; // "HELMPNAM" read as little-endian
    private const int Version = 1;

    /// <summary>Reads the map; a missing file is an empty map.</summary>
    /// <returns>The groups, or null with <paramref name="problem"/> when the file is unreadable or corrupt.</returns>
    public static List<ProcessHistoryGroup>? Load(string path, out string? problem)
    {
        problem = null;
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadUInt64() != Magic || reader.ReadInt32() != Version)
            {
                problem = "not a HELM process name file";
                return null;
            }

            var count = reader.ReadInt32();
            if (count < 0 || count > 1_000_000)
            {
                problem = "corrupt process name file";
                return null;
            }

            var groups = new List<ProcessHistoryGroup>(count);
            for (var i = 0; i < count; i++)
            {
                var id = reader.ReadString();
                var key = reader.ReadString();
                var name = reader.ReadString();
                if (!id.StartsWith("proc/", StringComparison.Ordinal) || key.Length == 0)
                {
                    problem = "corrupt process name file";
                    return null;
                }

                groups.Add(new ProcessHistoryGroup(key, name, id));
            }

            return groups;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException
            or DecoderFallbackException)
        {
            problem = e.Message;
            return null;
        }
    }

    /// <returns>Null when saved, otherwise why not.</returns>
    public static string? Save(string path, IEnumerable<ProcessHistoryGroup> groups)
    {
        var temporary = path + ".tmp";
        try
        {
            var list = groups as ICollection<ProcessHistoryGroup> ?? [.. groups];
            using (var stream = new FileStream(temporary, PrivateFiles.Options(FileMode.Create, FileAccess.Write, FileShare.None)))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(list.Count);
                foreach (var group in list)
                {
                    writer.Write(group.BaseId);
                    writer.Write(group.GroupKey);
                    writer.Write(group.Name);
                }
            }

            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Process names could not be saved to '{path}' ({e.Message}).";
        }
    }
}
