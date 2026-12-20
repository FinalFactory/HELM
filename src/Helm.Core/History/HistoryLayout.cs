using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Helm.Core.Sensors;

namespace Helm.Core.History;

/// <summary>
/// One aggregated bucket as stored. 20 bytes: float32 keeps the store compact, and graphs need no more precision.
/// A slot is valid only when <see cref="Count"/> is non-zero and <see cref="Key"/> is the bucket number asked for,
/// so slots never need clearing: stale data from before a gap simply does not match.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct HistoryBucket
{
    /// <summary>Bucket number: whole resolutions since <see cref="HistoryLayout.EpochTicks"/>.</summary>
    public uint Key;

    /// <summary>Samples in the bucket, for the running mean. 0 = empty slot.</summary>
    public uint Count;

    public float Min;
    public float Average;
    public float Max;
}

/// <summary>
/// Byte layout of the store, identical in memory and on disk (little-endian, native struct layout):
/// <code>
/// [header 4096 B][directory: capacity × 256 B][tier 0 rows][tier 1 rows]…
/// tier t = Capacity(t) rows, one per ring slot; row = capacity columns × 20 B bucket; column = sensor
/// </code>
/// Rows are slot-major (all sensors of one time slot side by side) rather than one region per sensor, because the
/// writer touches the same slot of every sensor on each tick: per tick it writes one contiguous run per tier
/// instead of tiers × sensors scattered cache lines and pages, and far fewer pages turn dirty between OS writebacks.
/// A sensor's fixed "region" is its column; readers stride through rows, which only happens on demand.
/// </summary>
internal sealed class HistoryLayout
{
    public const int HeaderBytes = 4096;
    public const int DirectoryEntryBytes = 256;
    public const int MaxIdBytes = DirectoryEntryBytes - sizeof(int);
    public const int BucketBytes = 20;
    public const int FormatVersion = 1;
    public const int MaxTiers = 32;

    private const int TierTableOffset = 64;
    private const int TierEntryBytes = 16;

    /// <summary>"HELMHIST" read as a little-endian 64-bit integer.</summary>
    public static readonly ulong Magic = BinaryPrimitives.ReadUInt64LittleEndian("HELMHIST"u8);

    /// <summary>
    /// Bucket numbers count from 2020-01-01 UTC so they fit 32 bits: at 1 s resolution until the year 2156.
    /// </summary>
    public static readonly long EpochTicks = HistorySegments.EpochTicks;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private HistoryLayout(HistoryTier[] tiers, int sensorCapacity)
    {
        Tiers = tiers;
        SensorCapacity = sensorCapacity;
        RowBytes = (long)sensorCapacity * BucketBytes;
        ResolutionTicks = new long[tiers.Length];
        TierCapacity = new int[tiers.Length];
        TierOffset = new long[tiers.Length];

        var offset = DirectoryOffset + (long)sensorCapacity * DirectoryEntryBytes;
        for (var t = 0; t < tiers.Length; t++)
        {
            ResolutionTicks[t] = tiers[t].Resolution.Ticks;
            TierCapacity[t] = tiers[t].Capacity;
            TierOffset[t] = offset;
            offset += tiers[t].Capacity * RowBytes;
        }

        TotalBytes = offset;
    }

    public HistoryTier[] Tiers { get; }
    public int SensorCapacity { get; }
    public long RowBytes { get; }
    public long[] ResolutionTicks { get; }
    public int[] TierCapacity { get; }
    public long[] TierOffset { get; }
    public long TotalBytes { get; }

    public static long DirectoryOffset => HeaderBytes;

    /// <summary>Bytes one sensor costs: its directory entry plus one bucket per slot of every tier.</summary>
    public static long BytesPerSensor(IReadOnlyList<HistoryTier> tiers)
    {
        long buckets = 0;
        foreach (var tier in tiers)
        {
            buckets += tier.Capacity;
        }

        return DirectoryEntryBytes + buckets * BucketBytes;
    }

    /// <summary>Validates the options and sizes the store to the largest whole number of sensors that fits.</summary>
    public static HistoryLayout Create(HistoryStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var tiers = options.Tiers?.ToArray() ?? throw new ArgumentException("Tiers must not be null.", nameof(options));
        if (tiers.Length is 0 or > MaxTiers)
        {
            throw new ArgumentException($"Between 1 and {MaxTiers} tiers are required.", nameof(options));
        }

        for (var t = 0; t < tiers.Length; t++)
        {
            var tier = tiers[t] ?? throw new ArgumentException("Tiers must not contain null.", nameof(options));
            if (tier.Resolution < TimeSpan.FromSeconds(1) || tier.Resolution.Ticks % TimeSpan.TicksPerSecond != 0)
            {
                throw new ArgumentException("Tier resolutions must be whole seconds.", nameof(options));
            }

            // Bounds keep every offset and index computation far away from overflow.
            if (tier.Capacity is < 1 or > 10_000_000)
            {
                throw new ArgumentException("Tier capacities must be between 1 and 10,000,000.", nameof(options));
            }

            if (t > 0 && tier.Resolution <= tiers[t - 1].Resolution)
            {
                throw new ArgumentException("Tiers must be ordered from finest to coarsest.", nameof(options));
            }
        }

        var perSensor = BytesPerSensor(tiers);
        var capacity = (options.MaxFileBytes - HeaderBytes) / perSensor;
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                $"MaxFileBytes {options.MaxFileBytes} is too small for one sensor ({HeaderBytes + perSensor} bytes).");
        }

        return new HistoryLayout(tiers, (int)Math.Min(capacity, 1_000_000));
    }

    public void WriteHeader(Span<byte> header)
    {
        header[..HeaderBytes].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], HeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], BucketBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], DirectoryEntryBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], SensorCapacity);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], Tiers.Length);
        BinaryPrimitives.WriteInt64LittleEndian(header[32..], TotalBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header[40..], EpochTicks);
        for (var t = 0; t < Tiers.Length; t++)
        {
            var entry = header[(TierTableOffset + t * TierEntryBytes)..];
            BinaryPrimitives.WriteInt64LittleEndian(entry, ResolutionTicks[t]);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], TierCapacity[t]);
        }
    }

    /// <summary>Compares a stored header with this layout.</summary>
    /// <returns>Null when it matches, otherwise why not (for the diagnostic).</returns>
    public string? CheckHeader(ReadOnlySpan<byte> header, long fileLength)
    {
        if (header.Length < HeaderBytes || BinaryPrimitives.ReadUInt64LittleEndian(header) != Magic)
        {
            return "not a HELM history file";
        }

        if (BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != FormatVersion)
        {
            return "different format version";
        }

        Span<byte> expected = stackalloc byte[HeaderBytes];
        WriteHeader(expected);
        if (!header[..HeaderBytes].SequenceEqual(expected))
        {
            return "different tiers or size cap";
        }

        return fileLength != TotalBytes ? "unexpected file length" : null;
    }

    // Encoding replaces lone surrogates instead of throwing; decoding is strict to detect corruption.
    public static bool FitsEntry(SensorId id) => Encoding.UTF8.GetByteCount(id.Value) <= MaxIdBytes;

    /// <summary>
    /// Writes a directory entry (the id must fit). The id is stored first and its length last, so a torn write
    /// reads as an empty entry.
    /// </summary>
    public static void WriteEntry(Span<byte> entry, SensorId id)
    {
        entry[..DirectoryEntryBytes].Clear();
        var length = Encoding.UTF8.GetBytes(id.Value, entry[sizeof(int)..DirectoryEntryBytes]);
        BinaryPrimitives.WriteInt32LittleEndian(entry, length);
    }

    /// <summary>Parses the directory: one optional id per column.</summary>
    /// <returns>Null when it matches, otherwise why the directory is corrupt.</returns>
    public string? ParseDirectory(ReadOnlySpan<byte> directory, SensorId?[] ids)
    {
        var seen = new HashSet<SensorId>();
        for (var column = 0; column < SensorCapacity; column++)
        {
            var entry = directory.Slice(column * DirectoryEntryBytes, DirectoryEntryBytes);
            var length = BinaryPrimitives.ReadInt32LittleEndian(entry);
            if (length == 0)
            {
                continue;
            }

            if (length is < 0 or > MaxIdBytes)
            {
                return "corrupt sensor directory";
            }

            string text;
            try
            {
                text = StrictUtf8.GetString(entry.Slice(sizeof(int), length));
            }
            catch (DecoderFallbackException)
            {
                return "corrupt sensor directory";
            }

            if (string.IsNullOrWhiteSpace(text) || !seen.Add(new SensorId(text)))
            {
                return "corrupt sensor directory";
            }

            ids[column] = new SensorId(text);
        }

        return null;
    }
}
