using System.Buffers.Binary;
using System.Text;

namespace Helm.Ipc.Protocol;

/// <summary>
/// Builds one framed message, little-endian. Reusable: <see cref="Start"/> resets it, so a thread that sends often
/// (the collector's dispatcher) keeps one writer and only allocates the finished message.
/// </summary>
/// <remarks>Not thread-safe.</remarks>
public sealed class MessageWriter
{
    private byte[] _buffer;
    private int _length;

    public MessageWriter(int initialCapacity = 256) =>
        _buffer = new byte[Math.Max(IpcProtocol.HeaderBytes, initialCapacity)];

    /// <summary>Bytes written so far, header included.</summary>
    public int Length => _length;

    /// <summary>Starts a new message; anything written before is discarded.</summary>
    public MessageWriter Start(MessageType type, uint correlationId = 0)
    {
        _length = IpcProtocol.HeaderBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(4), (ushort)type);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(6), correlationId);
        return this;
    }

    /// <summary>Finishes the message (patches the length) and returns an exact-size copy.</summary>
    public byte[] ToArray()
    {
        PatchLength();
        return _buffer.AsSpan(0, _length).ToArray();
    }

    /// <summary>Finishes the message and returns a view of the internal buffer, valid until the next write.</summary>
    public ReadOnlyMemory<byte> AsMemory()
    {
        PatchLength();
        return _buffer.AsMemory(0, _length);
    }

    public void WriteByte(byte value) => Reserve(1)[0] = value;

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteUInt16(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);

    public void WriteInt16(short value) => BinaryPrimitives.WriteInt16LittleEndian(Reserve(2), value);

    public void WriteInt32(int value) => BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);

    public void WriteUInt32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);

    public void WriteInt64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);

    public void WriteUInt64(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);

    public void WriteDouble(double value) => BinaryPrimitives.WriteDoubleLittleEndian(Reserve(8), value);

    public void WriteDoubles(ReadOnlySpan<double> values)
    {
        WriteCount(values.Length);
        var span = Reserve(values.Length * sizeof(double));
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(span[(i * sizeof(double))..], values[i]);
        }
    }

    /// <summary>A list length; readers check it against the bytes that follow.</summary>
    public void WriteCount(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, IpcProtocol.MaxListItems);
        WriteInt32(count);
    }

    /// <summary>UTF-8 with an int32 byte length; -1 encodes null.</summary>
    public void WriteString(string? value)
    {
        if (value is null)
        {
            WriteInt32(-1);
            return;
        }

        var bytes = Encoding.UTF8.GetByteCount(value);
        if (bytes > IpcProtocol.MaxStringBytes)
        {
            throw new ArgumentException($"String of {bytes} bytes exceeds the protocol limit.", nameof(value));
        }

        WriteInt32(bytes);
        Encoding.UTF8.GetBytes(value, Reserve(bytes));
    }

    public void WriteStrings(IReadOnlyCollection<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        WriteCount(values.Count);
        foreach (var value in values)
        {
            WriteString(value);
        }
    }

    /// <summary>UTC ticks and the offset in minutes.</summary>
    public void WriteTime(DateTimeOffset value)
    {
        WriteInt64(value.UtcTicks);
        WriteInt16((short)value.TotalOffsetMinutes);
    }

    public void WriteTimeSpan(TimeSpan value) => WriteInt64(value.Ticks);

    private Span<byte> Reserve(int count)
    {
        var needed = _length + count;
        if (needed > _buffer.Length)
        {
            if (needed > IpcProtocol.MaxServerMessageBytes + sizeof(uint))
            {
                throw new InvalidOperationException("The message exceeds the protocol size limit.");
            }

            Array.Resize(ref _buffer, Math.Max(needed, Math.Min(_buffer.Length * 2, IpcProtocol.MaxServerMessageBytes)));
        }

        var span = _buffer.AsSpan(_length, count);
        _length = needed;
        return span;
    }

    private void PatchLength() =>
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer, (uint)(_length - sizeof(uint)));
}
