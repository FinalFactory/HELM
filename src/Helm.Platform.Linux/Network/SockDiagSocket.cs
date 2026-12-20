using System.Runtime.InteropServices;
using Helm.Core.Network;
using Helm.Platform.Linux.Processes;

namespace Helm.Platform.Linux.Network;

/// <summary>
/// A <c>NETLINK_SOCK_DIAG</c> socket that dumps the kernel's TCP and UDP sockets (what <c>ss</c> uses): one request
/// per family and protocol, replies read into a reused buffer and parsed in place, so a steady-state dump allocates
/// nothing. Works unprivileged and lists every socket of the network namespace, with the owning uid and inode
/// (not the process: see <see cref="ProcessDescriptorIndex"/>). Not thread-safe: one owner, or a lock.
/// </summary>
/// <remarks>
/// Measured in Docker on the 9950X3D (2026-10-11, a handful of sockets): see the live tests. The cost grows with the
/// socket count (the kernel formats one message per socket, with tcp_info about 0.3 µs more each).
/// </remarks>
internal sealed unsafe partial class SockDiagSocket : IDisposable
{
    private const int AfNetlink = 16;
    private const int SockRaw = 3;
    private const int SockCloexec = 0x80000;
    private const int NetlinkSockDiag = 4;
    private const int SolSocket = 1;
    private const int SoRcvTimeo = 20;

    /// <summary>
    /// <c>MSG_TRUNC</c>: netlink then returns the datagram's real length even when the buffer is shorter.
    /// </summary>
    private const int MsgTrunc = 0x20;

    private const int EIntr = 4;

    /// <summary>Netlink dump datagrams are at most ~32 KiB (netlink_recvmsg caps max_recvmsg_len there).</summary>
    private const int InitialBufferLength = 64 * 1024;

    private readonly int _fd;
    private readonly byte[] _request = new byte[SockDiagParser.RequestDatagramLength];
    private byte[] _buffer = new byte[InitialBufferLength];
    private uint _sequence;
    private bool _disposed;

    private SockDiagSocket(int fd)
    {
        _fd = fd;
    }

    /// <summary>The error of the last failed dump (errno), for diagnostics.</summary>
    public int LastError { get; private set; }

    /// <summary>Opens the socket, or returns null (with the errno) when netlink sock_diag is not available.</summary>
    public static SockDiagSocket? TryOpen(out int errno)
    {
        errno = 0;
        if (!ProcessNative.IsSupported)
        {
            return null;
        }

        var fd = Socket(AfNetlink, SockRaw | SockCloexec, NetlinkSockDiag);
        if (fd < 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }

        // A dump never waits for the network, but a receive timeout keeps a misbehaving kernel from hanging the
        // sampling thread: struct timeval { 1 s, 0 µs } (64-bit).
        var timeout = stackalloc long[2] { 1, 0 };
        _ = SetSockOpt(fd, SolSocket, SoRcvTimeo, timeout, 16);
        return new SockDiagSocket(fd);
    }

    /// <summary>
    /// Appends every socket of one family and protocol in <paramref name="states"/> to <paramref name="sockets"/>.
    /// </summary>
    /// <returns>False when the dump failed (the kernel has no diag module for the protocol, or an I/O error).</returns>
    public bool TryDump(byte family, byte protocol, uint states, bool withTcpInfo, List<RawSocket> sockets)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(sockets);
        var transport = protocol == SockDiagParser.ProtocolUdp ? TransportProtocol.Udp : TransportProtocol.Tcp;
        var start = sockets.Count;
        var sequence = ++_sequence;
        SockDiagParser.WriteRequest(_request, sequence, family, protocol, states, withTcpInfo);

        // struct sockaddr_nl { sa_family_t nl_family; u16 pad; u32 nl_pid (0: the kernel); u32 nl_groups; }
        var address = stackalloc byte[12];
        new Span<byte>(address, 12).Clear();
        *(ushort*)address = AfNetlink;
        nint sent;
        fixed (byte* request = _request)
        {
            do
            {
                sent = SendTo(_fd, request, (nuint)_request.Length, 0, address, 12);
            }
            while (sent < 0 && Marshal.GetLastPInvokeError() == EIntr);
        }

        if (sent != _request.Length)
        {
            LastError = sent < 0 ? Marshal.GetLastPInvokeError() : 0;
            return false;
        }

        while (true)
        {
            nint received;
            fixed (byte* buffer = _buffer)
            {
                received = Recv(_fd, buffer, (nuint)_buffer.Length, MsgTrunc);
            }

            if (received < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == EIntr)
                {
                    continue;
                }

                LastError = errno;
                Drain();
                sockets.RemoveRange(start, sockets.Count - start);
                return false;
            }

            if (received > _buffer.Length)
            {
                // The datagram did not fit and its tail is lost: grow, drain the rest and dump again.
                _buffer = new byte[(int)received * 2];
                Drain();
                sockets.RemoveRange(start, sockets.Count - start);
                return TryDump(family, protocol, states, withTcpInfo, sockets);
            }

            var status = SockDiagParser.Parse(_buffer.AsSpan(0, (int)received), sequence, transport, sockets,
                out var error);
            if (status == DumpStatus.Done)
            {
                return true;
            }

            if (status == DumpStatus.Failed)
            {
                LastError = error;
                Drain();
                sockets.RemoveRange(start, sockets.Count - start);
                return false;
            }
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _ = Close(_fd);
        }
    }

    /// <summary>
    /// Discards datagrams left over from a failed dump (non-blocking), so the next dump starts clean.
    /// </summary>
    private void Drain()
    {
        const int msgDontWait = 0x40;
        fixed (byte* buffer = _buffer)
        {
            while (Recv(_fd, buffer, (nuint)_buffer.Length, msgDontWait | MsgTrunc) > 0)
            {
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    private static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static partial int SetSockOpt(int fd, int level, int name, void* value, uint length);

    [LibraryImport("libc", EntryPoint = "sendto", SetLastError = true)]
    private static partial nint SendTo(int fd, byte* buffer, nuint length, int flags, byte* address,
        uint addressLength);

    [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
    private static partial nint Recv(int fd, byte* buffer, nuint length, int flags);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
