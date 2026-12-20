using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Helm.Platform.Linux.IO;

/// <summary>
/// Reads <paramref name="buffer"/>.Length bytes at <paramref name="offset"/> without using or moving the file position.
/// </summary>
/// <returns>The number of bytes read (0 at the end), or -1 when the read failed.</returns>
internal delegate int PositionalRead(SafeFileHandle handle, Span<byte> buffer, long offset);

/// <summary>
/// A procfs or sysfs file kept open and re-read from offset 0 into a reused buffer, so periodic reads allocate
/// nothing and cost one <c>pread</c> per buffer-full. Use one instance per file, from the sampling thread only.
/// </summary>
/// <remarks>
/// On 64-bit Linux the reads go straight to <c>pread(2)</c>. <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/>
/// is not used there: when one <c>pread</c> fails with <c>ENXIO</c> or <c>ESPIPE</c> it switches the handle to plain
/// <c>read(2)</c> for good, which ignores the offset, so every later read of a sysfs attribute returns nothing.
/// sysfs passes driver errors through, and I2C drivers return <c>ENXIO</c> when a device does not answer once
/// (a DIMM temperature sensor or a battery fuel gauge NACKing on a shared SMBus). Here a failed read fails that
/// read only; the next one starts at offset 0 again. Errors cost no exception and no allocation.
/// </remarks>
internal sealed partial class SysFile : IDisposable
{
    private const int Eintr = 4;

    private static readonly PositionalRead DefaultRead = ReadDefault;

    // Cleared for good if the C library cannot be bound (then the portable path is the best there is).
    private static bool _useLibc = OperatingSystem.IsLinux() && Environment.Is64BitProcess;

    private readonly SafeFileHandle _handle;
    private readonly PositionalRead _read;
    private byte[] _buffer;

    private SysFile(string path, SafeFileHandle handle, int initialBufferSize, PositionalRead read)
    {
        Path = path;
        _handle = handle;
        _read = read;
        _buffer = new byte[Math.Max(64, initialBufferSize)];
    }

    public string Path { get; }

    /// <summary>True when reads use <c>pread(2)</c> directly (64-bit Linux), false for the portable fallback.</summary>
    internal static bool UsesLibcPread => _useLibc;

    /// <summary>Opens the file, or returns null when it does not exist or is not readable.</summary>
    public static SysFile? TryOpen(string path, int initialBufferSize = 4096) =>
        TryOpen(path, initialBufferSize, DefaultRead);

    /// <summary>Opens the file with a custom positional reader (tests inject kernel-like failures).</summary>
    internal static SysFile? TryOpen(string path, int initialBufferSize, PositionalRead read)
    {
        try
        {
            var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new SysFile(path, handle, initialBufferSize, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the whole current content. The span stays valid until the next read on this instance.
    /// </summary>
    /// <returns>False on an I/O error (device gone, permission revoked, read on a write-only attribute).</returns>
    public bool TryRead(out ReadOnlySpan<byte> content)
    {
        var total = 0;
        while (true)
        {
            if (total == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            var read = _read(_handle, _buffer.AsSpan(total), total);
            if (read < 0)
            {
                content = default;
                return false;
            }

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        content = _buffer.AsSpan(0, total);
        return true;
    }

    /// <summary>Reads a file holding one integer (most sysfs attributes).</summary>
    public bool TryReadInt64(out long value)
    {
        value = 0;
        return TryRead(out var content) && Ascii.TryParseInt64(Ascii.Trim(content), out value);
    }

    /// <summary>One-shot read of a small text file, for discovery (labels, names). Returns null if unreadable.</summary>
    public static string? ReadAllTextOrNull(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose() => _handle.Dispose();

    private static int ReadDefault(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        if (_useLibc)
        {
            try
            {
                return ReadWithLibc(handle, buffer, offset);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _useLibc = false;
            }
        }

        return ReadWithRandomAccess(handle, buffer, offset);
    }

    private static unsafe int ReadWithLibc(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        fixed (byte* pointer = buffer)
        {
            while (true)
            {
                var read = PRead(handle, pointer, (nuint)buffer.Length, offset);
                if (read >= 0)
                {
                    return (int)read;
                }

                if (Marshal.GetLastPInvokeError() != Eintr)
                {
                    return -1;
                }
            }
        }
    }

    /// <summary>Portable path for the fixture tests on Windows and for 32-bit processes (32-bit <c>off_t</c>).</summary>
    private static int ReadWithRandomAccess(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        try
        {
            return RandomAccess.Read(handle, buffer, offset);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return -1;
        }
    }

    // ssize_t pread(int fd, void *buf, size_t count, off_t offset); off_t is 64-bit in 64-bit processes. "libc" is
    // mapped to the C library's real file name by the runtime (libc.so.6 on glibc).
    [LibraryImport("libc", EntryPoint = "pread", SetLastError = true)]
    private static unsafe partial nint PRead(SafeFileHandle fd, byte* buffer, nuint count, long offset);
}
