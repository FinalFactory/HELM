using System.Buffers.Binary;
using System.Text;
using Helm.Core.Processes;

namespace Helm.Core.Diagnosis;

/// <summary>
/// The incident file next to the history: a small versioned binary format, written whole and atomically (temporary
/// file, then rename) and read with every field checked, so a damaged file is reported and replaced, never trusted.
/// </summary>
/// <remarks>
/// Layout, little-endian: <c>"HELMINCD"</c>, <c>i32 version</c> (1), <c>i32 count</c>, then the incidents newest
/// first: <c>16 bytes id</c>, <c>i64 UTC ticks</c>, <c>i16 offset minutes</c>, <c>u8 kind</c>, <c>i64 duration
/// ticks</c>, summary, evidence (<c>i32 count</c> + strings), limitations (same), top processes (<c>i32 count</c> +
/// group key, name, <c>f64</c> CPU, <c>f64</c> memory). Strings are a 7-bit encoded UTF-8 byte length plus the
/// bytes (<see cref="BinaryWriter.Write(string)"/>). Readers ignore bytes after the last incident.
/// </remarks>
public static class IncidentFile
{
    public const int Version = 1;

    /// <summary>Longest summary, evidence or limitation line kept, in characters.</summary>
    public const int MaxTextLength = 400;

    /// <summary>Most evidence lines, limitations and top processes kept per incident.</summary>
    public const int MaxItems = 12;

    private const int MaxStoredIncidents = 10_000;

    private static readonly byte[] Magic = "HELMINCD"u8.ToArray();
    // Reading is strict: damaged bytes are a damaged file. Writing replaces what cannot be encoded (a lone surrogate
    // from a window title or path) with U+FFFD instead of throwing; Clamp already did that, this is the safety net.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding WriteUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// Shortens an incident to the file's limits and replaces lone UTF-16 surrogates (which UTF-8 cannot encode) with
    /// U+FFFD, so what is kept in memory is exactly what survives a restart.
    /// </summary>
    public static Incident Clamp(Incident incident)
    {
        ArgumentNullException.ThrowIfNull(incident);
        return incident with
        {
            Summary = Text(incident.Summary),
            Evidence = Lines(incident.Evidence),
            Limitations = Lines(incident.Limitations),
            TopProcesses = [.. incident.TopProcesses.Take(MaxItems).Select(static p =>
                p with { GroupKey = Sanitize(p.GroupKey), Name = Sanitize(p.Name) })],
        };

        static string[] Lines(IReadOnlyList<string> lines) => [.. lines.Take(MaxItems).Select(Text)];

        static string Text(string text)
        {
            text = Sanitize(text);
            if (text.Length <= MaxTextLength)
            {
                return text;
            }

            // Cut on a character boundary: never between the halves of a surrogate pair.
            var cut = MaxTextLength - 1;
            if (char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }

            return text[..cut] + "…";
        }
    }

    /// <summary>The text with every unpaired surrogate replaced by U+FFFD; the same instance when there is none.</summary>
    private static string Sanitize(string text)
    {
        var span = text.AsSpan();
        var first = -1;
        for (var i = 0; i < span.Length; i++)
        {
            if (char.IsHighSurrogate(span[i]) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(span[i]))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return text;
        }

        return string.Create(text.Length, (text, first), static (destination, state) =>
        {
            state.text.AsSpan().CopyTo(destination);
            for (var i = state.first; i < destination.Length; i++)
            {
                if (char.IsHighSurrogate(destination[i]) && i + 1 < destination.Length &&
                    char.IsLowSurrogate(destination[i + 1]))
                {
                    i++;
                }
                else if (char.IsSurrogate(destination[i]))
                {
                    destination[i] = '\uFFFD';
                }
            }
        });
    }

    /// <summary>Encodes incidents (newest first), dropping the oldest until the result fits <paramref name="maxBytes"/>.</summary>
    public static byte[] Encode(IReadOnlyList<Incident> incidents, long maxBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(incidents);
        var count = incidents.Count;
        while (true)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, WriteUtf8, leaveOpen: true))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(count);
                for (var i = 0; i < count; i++)
                {
                    Write(writer, incidents[i]);
                }
            }

            if (stream.Length <= maxBytes || count == 0)
            {
                return stream.ToArray();
            }

            count--;
        }
    }

    /// <summary>Decodes a file's content.</summary>
    /// <exception cref="InvalidDataException">Not an incident file, an unknown version, or damaged.</exception>
    public static List<Incident> Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < Magic.Length + 8 || !data[..Magic.Length].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a HELM incident file.");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(data[Magic.Length..]);
        if (version != Version)
        {
            throw new InvalidDataException($"Incident file version {version} is not supported (this HELM reads {Version}).");
        }

        using var stream = new MemoryStream(data.ToArray(), writable: false);
        stream.Position = Magic.Length + sizeof(int);
        using var reader = new BinaryReader(stream, StrictUtf8);
        try
        {
            var count = reader.ReadInt32();
            if (count is < 0 or > MaxStoredIncidents)
            {
                throw new InvalidDataException($"Incident count {count} is out of range.");
            }

            var incidents = new List<Incident>(count);
            for (var i = 0; i < count; i++)
            {
                incidents.Add(Read(reader));
            }

            return incidents;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException or
            DecoderFallbackException or FormatException or OverflowException)
        {
            throw new InvalidDataException("The incident file is damaged: " + ex.Message, ex);
        }
    }

    /// <summary>Writes the file atomically: a temporary file in the same directory, flushed, then renamed over the old one.</summary>
    public static void Save(string path, IReadOnlyList<Incident> incidents, long maxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = Encode(incidents, maxBytes);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("The path has no directory.", nameof(path));
        PrivateFiles.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(full)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>Reads the file; an empty list when it does not exist.</summary>
    /// <exception cref="InvalidDataException">The file is damaged or of another version.</exception>
    /// <exception cref="IOException">It cannot be read.</exception>
    public static List<Incident> Load(string path, long maxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            return [];
        }

        var info = new FileInfo(path);
        if (info.Length > Math.Max(maxBytes, 1L << 20) * 4)
        {
            throw new InvalidDataException($"The incident file is {info.Length} bytes, far over its cap.");
        }

        return Decode(File.ReadAllBytes(path));
    }

    private static void Write(BinaryWriter writer, Incident incident)
    {
        Span<byte> id = stackalloc byte[16];
        incident.Id.TryWriteBytes(id);
        writer.Write(id);
        writer.Write(incident.Time.UtcTicks);
        writer.Write((short)incident.Time.Offset.TotalMinutes);
        writer.Write((byte)incident.Kind);
        writer.Write(incident.Duration.Ticks);
        writer.Write(incident.Summary);
        WriteLines(writer, incident.Evidence);
        WriteLines(writer, incident.Limitations);
        writer.Write(incident.TopProcesses.Count);
        foreach (var process in incident.TopProcesses)
        {
            writer.Write(process.GroupKey);
            writer.Write(process.Name);
            writer.Write(process.CpuPercent);
            writer.Write(process.MemoryBytes);
        }
    }

    private static void WriteLines(BinaryWriter writer, IReadOnlyList<string> lines)
    {
        writer.Write(lines.Count);
        foreach (var line in lines)
        {
            writer.Write(line);
        }
    }

    private static Incident Read(BinaryReader reader)
    {
        var id = new Guid(reader.ReadBytes(16));
        var utcTicks = reader.ReadInt64();
        var offsetMinutes = reader.ReadInt16();
        if (utcTicks < DateTimeOffset.MinValue.UtcTicks || utcTicks > DateTimeOffset.MaxValue.UtcTicks ||
            Math.Abs(offsetMinutes) > 14 * 60)
        {
            throw new InvalidDataException("An incident time is out of range.");
        }

        var offset = TimeSpan.FromMinutes(offsetMinutes);
        var local = utcTicks + offset.Ticks;
        if (local < DateTime.MinValue.Ticks || local > DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException("An incident time is out of range.");
        }

        var kind = (IncidentKind)reader.ReadByte();
        if (!Enum.IsDefined(kind))
        {
            throw new InvalidDataException($"Unknown incident kind {(byte)kind}.");
        }

        var duration = reader.ReadInt64();
        if (duration < 0)
        {
            throw new InvalidDataException("An incident duration is negative.");
        }

        var summary = ReadText(reader);
        var evidence = ReadLines(reader);
        var limitations = ReadLines(reader);
        var processCount = ReadCount(reader);
        var processes = new ProcessHistoryEntry[processCount];
        for (var i = 0; i < processCount; i++)
        {
            processes[i] = new ProcessHistoryEntry(ReadText(reader), ReadText(reader), reader.ReadDouble(),
                reader.ReadDouble());
        }

        return new Incident(id, new DateTimeOffset(local, offset), kind, TimeSpan.FromTicks(duration), summary,
            evidence, limitations, processes);
    }

    private static string[] ReadLines(BinaryReader reader)
    {
        var count = ReadCount(reader);
        var lines = new string[count];
        for (var i = 0; i < count; i++)
        {
            lines[i] = ReadText(reader);
        }

        return lines;
    }

    private static int ReadCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        return count is < 0 or > MaxItems
            ? throw new InvalidDataException($"A list of {count} items is out of range.")
            : count;
    }

    private static string ReadText(BinaryReader reader)
    {
        var text = reader.ReadString();
        // Group keys are paths (up to ~32 K characters on Windows); anything far longer is damage.
        return text.Length > 40_000 ? throw new InvalidDataException("A text is too long.") : text;
    }
}
