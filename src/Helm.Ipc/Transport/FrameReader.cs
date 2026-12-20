using System.Buffers.Binary;
using System.Net.Sockets;
using Helm.Ipc.Protocol;

namespace Helm.Ipc.Transport;

/// <summary>One received frame. <see cref="Payload"/> is only valid until the next read on the same reader.</summary>
public readonly record struct ReceivedMessage(MessageType Type, uint CorrelationId, ReadOnlyMemory<byte> Payload);

/// <summary>
/// Reads length-prefixed frames from a socket. The length is checked against a limit before anything is allocated,
/// the payload buffer only grows as bytes actually arrive (a peer that announces a large frame and sends nothing
/// costs nothing), and it is reused, so a steady stream of frames allocates nothing here.
/// </summary>
/// <remarks>One reader per socket, used by one loop at a time.</remarks>
public sealed class FrameReader(Socket socket, int maxMessageBytes)
{
    /// <summary>Growth step for a payload larger than the buffer, before the bytes have arrived.</summary>
    private const int GrowthStep = 64 * 1024;

    private readonly byte[] _header = new byte[IpcProtocol.HeaderBytes];
    private byte[] _payload = new byte[1024];

    /// <summary>
    /// Largest frame accepted, header length field included. A server starts low (only a hello may come before the
    /// handshake) and raises it once the client is registered.
    /// </summary>
    public int MaxMessageBytes { get; set; } = maxMessageBytes;

    /// <summary>Reads the next frame.</summary>
    /// <exception cref="EndOfStreamException">The peer closed the connection.</exception>
    /// <exception cref="ProtocolException">The length is out of range.</exception>
    public async ValueTask<ReceivedMessage> ReadAsync(CancellationToken cancellationToken)
    {
        await ReadExactlyAsync(_header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(_header);
        var max = MaxMessageBytes;
        if (length < IpcProtocol.MinimumLength || length > (uint)max)
        {
            throw new ProtocolException($"Frame length {length} is outside [{IpcProtocol.MinimumLength}, {max}].");
        }

        var type = (MessageType)BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(4));
        var id = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(6));
        var payloadLength = (int)length - IpcProtocol.MinimumLength;
        var filled = 0;
        while (filled < payloadLength)
        {
            if (filled == _payload.Length)
            {
                // Grows with what arrived, at most doubling: memory follows bytes received, not bytes announced.
                var grown = new byte[Math.Min(payloadLength, Math.Max(GrowthStep, _payload.Length * 2))];
                _payload.AsSpan(0, filled).CopyTo(grown);
                _payload = grown;
            }

            var end = Math.Min(payloadLength, _payload.Length);
            var n = await socket.ReceiveAsync(_payload.AsMemory(filled, end - filled), SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException("The peer closed the connection.");
            }

            filled += n;
        }

        return new ReceivedMessage(type, id, _payload.AsMemory(0, payloadLength));
    }

    private async ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await socket.ReceiveAsync(buffer[read..], SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException("The peer closed the connection.");
            }

            read += n;
        }
    }
}
