using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Helm.Platform.MacOS.Interop;

/// <summary>
/// sysctl readers. Names are NUL-terminated UTF-8 literals (<c>"hw.memsize\0"u8</c>), so a call marshals nothing.
/// String reads allocate and are meant for discovery; numeric and struct reads are allocation-free.
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class Sysctl
{
    /// <summary>
    /// Reads an integer sysctl of 4 or 8 bytes (both exist: <c>hw.logicalcpu</c> is an int, <c>hw.memsize</c> a
    /// uint64, and <c>hw.pagesize</c> changed width across releases).
    /// </summary>
    public static bool TryGetUInt64(ReadOnlySpan<byte> nameZ, out ulong value)
    {
        CheckTerminated(nameZ);
        ulong buffer = 0;
        nuint length = sizeof(ulong);
        fixed (byte* name = nameZ)
        {
            if (NativeMethods.SysctlByName(name, &buffer, &length, null, 0) != 0)
            {
                value = 0;
                return false;
            }
        }

        return DarwinDecoding.TryDecodeUnsigned(new ReadOnlySpan<byte>(&buffer, (int)length), out value);
    }

    /// <summary>Reads a sysctl that returns exactly one <typeparamref name="T"/>.</summary>
    public static bool TryGetStruct<T>(ReadOnlySpan<byte> nameZ, out T value)
        where T : unmanaged
    {
        CheckTerminated(nameZ);
        T buffer = default;
        nuint length = (nuint)sizeof(T);
        fixed (byte* name = nameZ)
        {
            var ok = NativeMethods.SysctlByName(name, &buffer, &length, null, 0) == 0 && length == (nuint)sizeof(T);
            value = ok ? buffer : default;
            return ok;
        }
    }

    /// <summary>Reads a string sysctl (<c>kern.hostname</c>, <c>machdep.cpu.brand_string</c>). Allocates.</summary>
    public static string? GetString(ReadOnlySpan<byte> nameZ)
    {
        CheckTerminated(nameZ);
        fixed (byte* name = nameZ)
        {
            nuint length = 0;
            if (NativeMethods.SysctlByName(name, null, &length, null, 0) != 0 || length == 0 || length > 4096)
            {
                return null;
            }

            var buffer = new byte[(int)length];
            fixed (byte* data = buffer)
            {
                if (NativeMethods.SysctlByName(name, data, &length, null, 0) != 0)
                {
                    return null;
                }
            }

            var text = DarwinDecoding.DecodeCString(buffer.AsSpan(0, (int)Math.Min(length, (nuint)buffer.Length)));
            return text.Length == 0 ? null : text;
        }
    }

    /// <summary>Resolves a name to its MIB once, so hot paths can call <c>sysctl</c> without a name lookup.</summary>
    public static int[]? GetMib(ReadOnlySpan<byte> nameZ)
    {
        CheckTerminated(nameZ);
        Span<int> mib = stackalloc int[12]; // CTL_MAXNAME (bsd/sys/sysctl.h)
        nuint count = (nuint)mib.Length;
        fixed (byte* name = nameZ)
        fixed (int* mibPointer = mib)
        {
            if (NativeMethods.SysctlNameToMib(name, mibPointer, &count) != 0 || count == 0)
            {
                return null;
            }
        }

        return mib[..(int)count].ToArray();
    }

    /// <summary>Reads exactly one <typeparamref name="T"/> through a MIB resolved with <see cref="GetMib"/>.</summary>
    public static bool TryGetStruct<T>(int[] mib, out T value)
        where T : unmanaged
    {
        T buffer = default;
        nuint length = (nuint)sizeof(T);
        fixed (int* name = mib)
        {
            var ok = NativeMethods.Sysctl(name, (uint)mib.Length, &buffer, &length, null, 0) == 0 &&
                length == (nuint)sizeof(T);
            value = ok ? buffer : default;
            return ok;
        }
    }

    /// <summary>
    /// Fills <paramref name="buffer"/> with the output of a MIB, growing it (rarely, and only then allocating) when the
    /// kernel reports it is too small. Returns the number of bytes written, or -1 on failure.
    /// </summary>
    public static int Read(ReadOnlySpan<int> mib, ref byte[] buffer)
    {
        fixed (int* name = mib)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                nuint length = (nuint)buffer.Length;
                fixed (byte* data = buffer)
                {
                    if (NativeMethods.Sysctl(name, (uint)mib.Length, data, &length, null, 0) == 0)
                    {
                        return (int)length;
                    }
                }

                if (Marshal.GetLastPInvokeError() != NativeMethods.ENoMem)
                {
                    return -1;
                }

                // Too small: ask for the size, then leave headroom because the list can grow between the calls.
                nuint needed = 0;
                if (NativeMethods.Sysctl(name, (uint)mib.Length, null, &needed, null, 0) != 0)
                {
                    return -1;
                }

                buffer = new byte[(int)Math.Max((ulong)buffer.Length * 2, (ulong)needed + (ulong)needed / 4 + 256)];
            }
        }

        return -1;
    }

    private static void CheckTerminated(ReadOnlySpan<byte> nameZ)
    {
        if (nameZ.IsEmpty || nameZ[^1] != 0)
        {
            throw new ArgumentException("sysctl names must be NUL-terminated.", nameof(nameZ));
        }
    }
}

/// <summary>Byte-level decoding shared by the sysctl and IOKit readers. Pure, so it is tested on any OS.</summary>
internal static class DarwinDecoding
{
    /// <summary>
    /// Decodes a 1, 2, 4 or 8 byte little-endian unsigned integer (both Apple ABIs are little-endian).
    /// </summary>
    public static bool TryDecodeUnsigned(ReadOnlySpan<byte> data, out ulong value)
    {
        switch (data.Length)
        {
            case 1:
                value = data[0];
                return true;
            case 2:
                value = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data);
                return true;
            case 4:
                value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
                return true;
            case 8:
                value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data);
                return true;
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>UTF-8 up to the first NUL, trimmed (IOKit model strings are space padded).</summary>
    public static string DecodeCString(ReadOnlySpan<byte> data)
    {
        var end = data.IndexOf((byte)0);
        if (end >= 0)
        {
            data = data[..end];
        }

        return Encoding.UTF8.GetString(data).Trim();
    }
}
