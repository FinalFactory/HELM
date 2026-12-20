using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Helm.Ipc.Protocol;

/// <summary>Decodes one payload.</summary>
public delegate T PayloadDecoder<out T>(ref MessageReader reader);

/// <summary>
/// Reads one message payload, little-endian. The trust boundary: every length, count and enum value is checked, and
/// anything that does not fit throws <see cref="ProtocolException"/>, never another exception and never a large
/// allocation driven by a garbled count.
/// </summary>
public ref struct MessageReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public MessageReader(ReadOnlySpan<byte> payload)
    {
        _data = payload;
        _position = 0;
    }

    /// <summary>Bytes not read yet. Trailing bytes are allowed: a newer peer may append fields.</summary>
    public readonly int Remaining => _data.Length - _position;

    public byte ReadByte() => Take(1)[0];

    public bool ReadBool() => ReadByte() switch
    {
        0 => false,
        1 => true,
        var other => throw new ProtocolException($"Invalid boolean {other}."),
    };

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    /// <summary>An int32 that must lie in <c>[min, max]</c>.</summary>
    public int ReadInt32(int min, int max)
    {
        var value = ReadInt32();
        return value < min || value > max ? throw new ProtocolException($"Value {value} is outside [{min}, {max}].") : value;
    }

    /// <summary>
    /// A list length. Each item takes at least <paramref name="minItemBytes"/>, so a count that the remaining bytes
    /// cannot hold is rejected before anything is allocated for it.
    /// </summary>
    public int ReadCount(int minItemBytes, int max = IpcProtocol.MaxListItems)
    {
        var count = ReadInt32();
        if (count < 0 || count > max)
        {
            throw new ProtocolException($"List length {count} is outside [0, {max}].");
        }

        if ((long)count * Math.Max(1, minItemBytes) > Remaining)
        {
            throw new ProtocolException($"List of {count} items does not fit in the {Remaining} remaining bytes.");
        }

        return count;
    }

    public double[] ReadDoubles()
    {
        var count = ReadCount(sizeof(double));
        var values = new double[count];
        var span = Take(count * sizeof(double));
        for (var i = 0; i < count; i++)
        {
            values[i] = BinaryPrimitives.ReadDoubleLittleEndian(span[(i * sizeof(double))..]);
        }

        return values;
    }

    /// <summary>A string that may be null.</summary>
    public string? ReadNullableString()
    {
        var length = ReadInt32();
        if (length == -1)
        {
            return null;
        }

        if (length < 0 || length > IpcProtocol.MaxStringBytes)
        {
            throw new ProtocolException($"String length {length} is invalid.");
        }

        var bytes = Take(length);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ProtocolException("String is not valid UTF-8.", ex);
        }
    }

    public string ReadString() => ReadNullableString() ?? throw new ProtocolException("Unexpected null string.");

    /// <summary>
    /// A string that may be null; returns <paramref name="reuse"/> itself when the bytes are its UTF-8 encoding, so a
    /// receiver that sees the same text again and again (process names, paths) allocates nothing for it.
    /// </summary>
    public string? ReadNullableString(string? reuse)
    {
        var start = _position;
        var length = ReadInt32();
        if (length == -1 || reuse is null || length < 0 || length > Remaining)
        {
            _position = start;
            return ReadNullableString();
        }

        var bytes = _data.Slice(_position, length);
        if (!Utf8Equals(bytes, reuse))
        {
            _position = start;
            return ReadNullableString();
        }

        _position += length;
        return reuse;
    }

    /// <summary>Like <see cref="ReadNullableString(string?)"/>, for a string that must not be null.</summary>
    public string ReadString(string? reuse) =>
        ReadNullableString(reuse) ?? throw new ProtocolException("Unexpected null string.");

    /// <summary>Whether <paramref name="utf8"/> is exactly the UTF-8 encoding of <paramref name="text"/>, without allocating.</summary>
    private static bool Utf8Equals(ReadOnlySpan<byte> utf8, string text)
    {
        if (System.Text.Ascii.IsValid(utf8))
        {
            return utf8.Length == text.Length && System.Text.Ascii.Equals(utf8, text);
        }

        const int MaxCompared = 1024;
        if (utf8.Length > MaxCompared)
        {
            return false;
        }

        Span<byte> encoded = stackalloc byte[MaxCompared];
        return System.Text.Unicode.Utf8.FromUtf16(text, encoded, out _, out var written, replaceInvalidSequences: false) ==
            System.Buffers.OperationStatus.Done && encoded[..written].SequenceEqual(utf8);
    }

    /// <summary>Reads a list of doubles into <paramref name="destination"/>, which must have exactly the list's length.</summary>
    /// <returns>False (nothing consumed beyond the count) when the list has another length.</returns>
    public bool TryReadDoubles(Span<double> destination)
    {
        var start = _position;
        var count = ReadCount(sizeof(double));
        if (count != destination.Length)
        {
            _position = start;
            return false;
        }

        var span = Take(count * sizeof(double));
        for (var i = 0; i < count; i++)
        {
            destination[i] = BinaryPrimitives.ReadDoubleLittleEndian(span[(i * sizeof(double))..]);
        }

        return true;
    }

    /// <summary>A string that must not be empty or white space (ids).</summary>
    public string ReadId()
    {
        var value = ReadString();
        return string.IsNullOrWhiteSpace(value) ? throw new ProtocolException("Empty identifier.") : value;
    }

    public string[] ReadStrings()
    {
        var count = ReadCount(sizeof(int));
        var values = new string[count];
        for (var i = 0; i < count; i++)
        {
            values[i] = ReadString();
        }

        return values;
    }

    public DateTimeOffset ReadTime()
    {
        var ticks = ReadInt64();
        var offset = ReadInt16();
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks || offset < -14 * 60 || offset > 14 * 60)
        {
            throw new ProtocolException("Time out of range.");
        }

        var local = ticks + (offset * TimeSpan.TicksPerMinute);
        if (local < DateTime.MinValue.Ticks || local > DateTime.MaxValue.Ticks)
        {
            throw new ProtocolException("Time out of range.");
        }

        return new DateTimeOffset(local, TimeSpan.FromMinutes(offset));
    }

    public TimeSpan ReadTimeSpan() => TimeSpan.FromTicks(ReadInt64());

    /// <summary>An enum stored in one byte; undefined values are rejected.</summary>
    public TEnum ReadEnum8<TEnum>()
        where TEnum : struct, Enum
    {
        if (Unsafe.SizeOf<TEnum>() != sizeof(byte))
        {
            throw new InvalidOperationException($"{typeof(TEnum).Name} is not a one-byte enum.");
        }

        var raw = ReadByte();
        var value = Unsafe.As<byte, TEnum>(ref raw);
        return Enum.IsDefined(value) ? value : throw new ProtocolException($"Undefined {typeof(TEnum).Name} {raw}.");
    }

    /// <summary>An enum stored in two bytes; undefined values are rejected.</summary>
    public TEnum ReadEnum16<TEnum>()
        where TEnum : struct, Enum
    {
        if (Unsafe.SizeOf<TEnum>() != sizeof(ushort))
        {
            throw new InvalidOperationException($"{typeof(TEnum).Name} is not a two-byte enum.");
        }

        var raw = ReadUInt16();
        var value = Unsafe.As<ushort, TEnum>(ref raw);
        return Enum.IsDefined(value) ? value : throw new ProtocolException($"Undefined {typeof(TEnum).Name} {raw}.");
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > Remaining)
        {
            throw new ProtocolException($"Message truncated: needed {count} bytes, {Remaining} left.");
        }

        var span = _data.Slice(_position, count);
        _position += count;
        return span;
    }
}
