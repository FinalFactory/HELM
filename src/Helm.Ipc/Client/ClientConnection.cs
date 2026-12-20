using System.Collections.Concurrent;
using System.Net.Sockets;
using Helm.Ipc.Protocol;
using Helm.Ipc.Transport;

namespace Helm.Ipc.Client;

/// <summary>A decoded reply: its type (the request type with the reply flag, or <see cref="MessageType.Error"/>) and payload.</summary>
internal readonly record struct Reply(MessageType Type, byte[] Payload);

/// <summary>
/// One connection to a collector: synchronous connect and handshake, a receive loop, synchronous sends and
/// correlation of replies. Knows nothing about sessions; <see cref="RemoteSession"/> owns the state.
/// </summary>
internal sealed class ClientConnection : IDisposable
{
    private readonly Socket _socket;
    private readonly FrameReader _reader;
    private readonly Lock _sendLock = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<Reply>> _pending = new();
    private readonly CancellationTokenSource _closing = new();
    private int _nextId;
    private int _closed;

    private ClientConnection(Socket socket)
    {
        _socket = socket;
        _reader = new FrameReader(socket, IpcProtocol.MaxServerMessageBytes);
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>
    /// Connects and says hello. Returns null when nothing listens at <paramref name="socketPath"/> (no collector) or
    /// it does not answer like a collector within <paramref name="timeout"/>; <paramref name="error"/> says why.
    /// </summary>
    public static ClientConnection? TryConnect(string socketPath, HelloMessage hello, TimeSpan timeout,
        out WelcomeMessage? welcome, out string? error)
    {
        welcome = null;
        if (!File.Exists(socketPath))
        {
            error = "no collector socket at " + socketPath;
            return null;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        ClientConnection? connection = null;
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            socket.SendTimeout = (int)Math.Max(1000, timeout.TotalMilliseconds * 4);
            connection = new ClientConnection(socket);
            var writer = new MessageWriter();
            writer.Start(MessageType.Hello);
            MessageCodec.Write(writer, hello);
            connection.Send(writer.AsMemory().Span);

            using var cts = new CancellationTokenSource(timeout);
            var message = connection._reader.ReadAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            var reader = new MessageReader(message.Payload.Span);
            if (message.Type == MessageType.Error)
            {
                error = "collector refused the connection: " + MessageCodec.ReadError(ref reader).Message;
                connection.Dispose();
                return null;
            }

            if (message.Type != MessageType.Welcome)
            {
                throw new ProtocolException($"Expected welcome, got message type {(ushort)message.Type}.");
            }

            welcome = MessageCodec.ReadWelcome(ref reader);
            error = null;
            return connection;
        }
        catch (Exception ex) when (ex is SocketException or ProtocolException or OperationCanceledException or
            EndOfStreamException or IOException or ArgumentException)
        {
            error = ex is OperationCanceledException ? "the collector did not answer in time" : ex.Message;
            if (connection is not null)
            {
                connection.Dispose();
            }
            else
            {
                socket.Dispose();
            }

            return null;
        }
    }

    /// <summary>Reads the next message. Receive loop only.</summary>
    public ValueTask<ReceivedMessage> ReadAsync() => _reader.ReadAsync(_closing.Token);

    /// <summary>Sends a finished message. Thread-safe. Throws when the connection is closed or the send fails.</summary>
    public void Send(ReadOnlySpan<byte> message)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        lock (_sendLock)
        {
            while (!message.IsEmpty)
            {
                var sent = _socket.Send(message, SocketFlags.None);
                message = message[sent..];
            }
        }
    }

    /// <summary>Registers a call and returns its id and completion; the caller sends the request with that id.</summary>
    public (uint Id, Task<Reply> Completion) Register()
    {
        var completion = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id;
        do
        {
            id = (uint)Interlocked.Increment(ref _nextId);
        }
        while (id == 0 || !_pending.TryAdd(id, completion));

        if (IsClosed)
        {
            Cancel(id);
        }

        return (id, completion.Task);
    }

    /// <summary>Forgets a call (timed out); a late reply is dropped.</summary>
    public void Cancel(uint id)
    {
        if (_pending.TryRemove(id, out var completion))
        {
            completion.TrySetCanceled();
        }
    }

    /// <summary>Completes the call a reply belongs to. Returns false for an unknown id (a reply that came too late).</summary>
    public bool Complete(uint id, MessageType type, ReadOnlySpan<byte> payload)
    {
        if (!_pending.TryRemove(id, out var completion))
        {
            return false;
        }

        completion.TrySetResult(new Reply(type, payload.ToArray()));
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _closing.Cancel();
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }

        _socket.Dispose();
        foreach (var id in _pending.Keys)
        {
            Cancel(id);
        }

        _closing.Dispose();
    }
}
