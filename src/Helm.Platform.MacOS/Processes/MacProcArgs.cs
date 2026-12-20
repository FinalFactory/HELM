using System.Buffers.Binary;
using System.Text;

namespace Helm.Platform.MacOS.Processes;

/// <summary>
/// Parses the <c>sysctl(KERN_PROCARGS2)</c> buffer: <c>int argc</c>, the executable path, NUL padding, then
/// <c>argc</c> NUL-terminated arguments followed by the environment (bsd/kern/kern_sysctl.c, sysctl_procargsx).
/// Pure, so it is tested on any OS.
/// </summary>
internal static class MacProcArgs
{
    /// <returns>The arguments joined with spaces, or null when the buffer is malformed or has no arguments.</returns>
    public static string? JoinArguments(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < sizeof(int))
        {
            return null;
        }

        // Native (little-endian) int, as the kernel copies it out.
        var argc = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        if (argc <= 0)
        {
            return null;
        }

        var rest = buffer[sizeof(int)..];
        var pathEnd = rest.IndexOf((byte)0);
        if (pathEnd < 0)
        {
            return null;
        }

        rest = rest[pathEnd..];
        var start = rest.IndexOfAnyExcept((byte)0);
        if (start < 0)
        {
            return null;
        }

        rest = rest[start..];
        var builder = new StringBuilder();
        for (var i = 0; i < argc && !rest.IsEmpty; i++)
        {
            var end = rest.IndexOf((byte)0);
            var argument = end < 0 ? rest : rest[..end];
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append(Encoding.UTF8.GetString(argument));
            rest = end < 0 ? default : rest[(end + 1)..];
        }

        return builder.ToString();
    }
}

/// <summary>
/// The one <c>KERN_PROCARGS2</c> buffer of a process source. <c>KERN_ARGMAX</c> is 1 MiB on current macOS, so a
/// buffer per call would be a zeroed large-object-heap allocation per new process (hundreds of MiB on the first tick,
/// a gen2 collection per burst of short-lived compiler processes). It is allocated once, on the first command line
/// that can be read, and kept. Single-threaded, like its owner. Pure, so it is tested on any OS.
/// </summary>
internal sealed class ProcArgsBuffer(int argumentMax)
{
    private byte[]? _buffer;

    /// <summary>The buffer, or null when <c>KERN_ARGMAX</c> was unknown (command lines are then not read).</summary>
    public byte[]? Get() => argumentMax <= 0 ? null : _buffer ??= new byte[argumentMax];

    /// <summary>
    /// Whether <c>KERN_PROCARGS2</c> can succeed. XNU applies the same same-user check to it as to
    /// <c>PROC_PIDTASKALLINFO</c>, so when that failed and the caller is not root the call (and the buffer) is skipped.
    /// </summary>
    public static bool CanRead(bool taskInfoReadable, uint effectiveUserId) => taskInfoReadable || effectiveUserId == 0;
}
