using System.Buffers.Binary;
using System.Text;

namespace Helm.Core.Network;

/// <summary>
/// The connection log and the application names of the network activity, persisted next to its traffic history:
/// a small versioned binary format, written whole and atomically (temporary file, then rename) and read with every
/// field checked, so a damaged file is reported and replaced, never trusted. Same rules as the incident file.
/// </summary>
/// <remarks>
/// Layout, little-endian: <c>"HELMNACT"</c>, <c>i32 version</c> (1), <c>i32 app count</c>, per app: key, name, store
/// id prefix (<c>net/&lt;hash&gt;</c>); <c>i32 entry count</c>, per entry: <c>i32 app index</c>, <c>u8 protocol</c>,
/// remote address text, <c>i32 port</c>, <c>i64</c> first and last seen (UTC ticks). Strings are a 7-bit encoded
/// UTF-8 byte length plus the bytes (<see cref="BinaryWriter.Write(string)"/>).
/// </remarks>
internal static class NetworkActivityFile
{
    public const int Version = 1;

    /// <summary>A file larger than this is damage, whatever the cap: 1,000,000 entries would not reach it.</summary>
    public const long MaxFileBytes = 128L << 20;

    private const int MaxApps = 1_000_000;
    private const int MaxEntries = 1_000_000;
    private const int MaxText = 40_000;

    private static readonly byte[] Magic = "HELMNACT"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding WriteUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static byte[] Encode(IReadOnlyList<App> apps, IReadOnlyList<Entry> entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, WriteUtf8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(apps.Count);
            foreach (var app in apps)
            {
                writer.Write(app.Key);
                writer.Write(app.Name);
                writer.Write(app.BaseId);
            }

            writer.Write(entries.Count);
            foreach (var entry in entries)
            {
                writer.Write(entry.App);
                writer.Write((byte)entry.Protocol);
                writer.Write(entry.Address);
                writer.Write(entry.Port);
                writer.Write(entry.FirstSeenUtcTicks);
                writer.Write(entry.LastSeenUtcTicks);
            }
        }

        return stream.ToArray();
    }

    /// <exception cref="InvalidDataException">Not a network activity file, an unknown version, or damaged.</exception>
    public static (List<App> Apps, List<Entry> Entries) Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < Magic.Length + 8 || !data[..Magic.Length].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a HELM network activity file.");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(data[Magic.Length..]);
        if (version != Version)
        {
            throw new InvalidDataException($"Network activity file version {version} is not supported (this HELM reads {Version}).");
        }

        using var stream = new MemoryStream(data.ToArray(), writable: false);
        stream.Position = Magic.Length + sizeof(int);
        using var reader = new BinaryReader(stream, StrictUtf8);
        try
        {
            var appCount = Count(reader, MaxApps);
            var apps = new List<App>(Math.Min(appCount, 4096));
            for (var i = 0; i < appCount; i++)
            {
                var key = Text(reader);
                var name = Text(reader);
                var baseId = Text(reader);
                if (key.Length == 0 || !baseId.StartsWith("net/", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("An application entry is damaged.");
                }

                apps.Add(new App(key, name, baseId));
            }

            var entryCount = Count(reader, MaxEntries);
            var entries = new List<Entry>(Math.Min(entryCount, 4096));
            for (var i = 0; i < entryCount; i++)
            {
                var app = reader.ReadInt32();
                var protocol = (TransportProtocol)reader.ReadByte();
                var address = Text(reader);
                var port = reader.ReadInt32();
                var first = reader.ReadInt64();
                var last = reader.ReadInt64();
                if (app < 0 || app >= apps.Count || !Enum.IsDefined(protocol) || port is < 0 or > 65535 ||
                    !ValidTicks(first) || !ValidTicks(last) || first > last ||
                    !System.Net.IPAddress.TryParse(address, out _))
                {
                    throw new InvalidDataException("A connection entry is damaged.");
                }

                entries.Add(new Entry(app, protocol, address, port, first, last));
            }

            return (apps, entries);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException or
            DecoderFallbackException or FormatException or OverflowException)
        {
            throw new InvalidDataException("The network activity file is damaged: " + ex.Message, ex);
        }
    }

    /// <summary>Writes the file atomically: a temporary file in the same directory, flushed, then renamed over the old one.</summary>
    public static void Save(string path, byte[] bytes)
    {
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

    /// <summary>Reads the file; nothing when it does not exist.</summary>
    /// <exception cref="InvalidDataException">The file is damaged, too large or of another version.</exception>
    /// <exception cref="IOException">It cannot be read.</exception>
    public static (List<App> Apps, List<Entry> Entries) Load(string path)
    {
        if (!File.Exists(path))
        {
            return ([], []);
        }

        var length = new FileInfo(path).Length;
        if (length > MaxFileBytes)
        {
            throw new InvalidDataException($"The network activity file is {length} bytes, far over its cap.");
        }

        return Decode(File.ReadAllBytes(path));
    }

    private static int Count(BinaryReader reader, int max)
    {
        var count = reader.ReadInt32();
        return count < 0 || count > max ? throw new InvalidDataException($"A list of {count} items is out of range.") : count;
    }

    private static string Text(BinaryReader reader)
    {
        var text = reader.ReadString();
        return text.Length > MaxText ? throw new InvalidDataException("A text is too long.") : text;
    }

    private static bool ValidTicks(long ticks) =>
        ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks;

    /// <param name="Key">Application group key.</param>
    /// <param name="Name">Display name.</param>
    /// <param name="BaseId">Store id prefix.</param>
    public sealed record App(string Key, string Name, string BaseId);

    /// <param name="App">Index into the application list.</param>
    /// <param name="Protocol">TCP or UDP.</param>
    /// <param name="Address">Remote address text.</param>
    /// <param name="Port">Remote port.</param>
    /// <param name="FirstSeenUtcTicks">First seen.</param>
    /// <param name="LastSeenUtcTicks">Last seen.</param>
    public readonly record struct Entry(int App, TransportProtocol Protocol, string Address, int Port,
        long FirstSeenUtcTicks, long LastSeenUtcTicks);
}
