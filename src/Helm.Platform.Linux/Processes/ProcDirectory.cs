using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Helm.Platform.Linux.Processes;

/// <summary>A per-process procfs file HELM reads every tick.</summary>
internal enum PidFile : byte
{
    Stat,
    Statm,
    Io,

    /// <summary>Only read while an expensive field that needs it (peak working set) is enabled.</summary>
    Status,
}

/// <summary>Receives the descriptors of a process from <see cref="ProcDirectory.ListDescriptors"/>.</summary>
internal interface IDescriptorVisitor
{
    /// <param name="descriptor">The descriptor number.</param>
    /// <param name="target">The link target; only valid during the call.</param>
    void Visit(int descriptor, ReadOnlySpan<byte> target);
}

/// <summary>Outcome of opening or reading a per-process file.</summary>
internal enum ProcFileStatus : byte
{
    Ok,

    /// <summary>The process exited (<c>ENOENT</c>, <c>ESRCH</c>): normal, skip it.</summary>
    Gone,

    /// <summary>Not readable for this user (<c>EACCES</c>, <c>EPERM</c>), such as another user's <c>io</c>.</summary>
    Denied,

    /// <summary>The descriptor limit is reached (<c>EMFILE</c>, <c>ENFILE</c>).</summary>
    TooManyFiles,

    Failed,
}

/// <summary>
/// The procfs root: lists process ids, opens and reads <c>{proc}/&lt;pid&gt;/{stat,statm,io,status}</c>, lists a
/// process's descriptors (<c>fd/</c>) and reads their <c>fdinfo/</c>. Not thread-safe: one owner (the sampling
/// thread, or callers serialized by a lock).
/// </summary>
/// <remarks>
/// On 64-bit Linux, process ids are listed with <c>rewinddir</c>/<c>readdir</c> on one directory stream kept open,
/// and files are opened with <c>openat</c> relative to it from a reused path buffer, so neither listing nor opening
/// allocates. Measured in Docker (1003 processes, 2026-10-10): <c>readdir</c> of <c>/proc</c> 0.29 ms per pass and
/// no allocation; <c>Directory.EnumerateDirectories</c> 0.40 ms and 42 KB per pass (a string per entry). Elsewhere
/// (fixture tests on Windows) the portable path uses <see cref="Directory"/>, <see cref="File.OpenHandle"/> and
/// <see cref="RandomAccess"/>, which allocate.
/// </remarks>
internal sealed unsafe class ProcDirectory : IDisposable
{
    private readonly string _root;
    private readonly DirectoryStreamHandle? _stream;
    private readonly int _directoryFd = -1;

    // "<pid>/fdinfo/<fd>\0": 10 digits, '/', "fdinfo", '/', 10 digits, NUL = 29 bytes, the longest path built.
    private readonly byte[] _path = new byte[48];

    // Target of one descriptor link. Longer targets are cut, which only matters for file paths HELM ignores.
    private readonly byte[] _link = new byte[256];

    private ProcDirectory(string root, DirectoryStreamHandle? stream)
    {
        _root = root;
        _stream = stream;
        if (stream is not null)
        {
            _directoryFd = ProcessNative.DirFd(stream.DangerousGetHandle());
        }
    }

    /// <summary>True when the allocation-free libc path is used.</summary>
    public bool IsNative => _stream is not null;

    public string Root => _root;

    /// <summary>Opens the procfs root, or returns null when it is not a readable directory.</summary>
    /// <param name="root">The <c>/proc</c> directory (or a fixture copy).</param>
    /// <param name="allowNative">False forces the portable path (tests).</param>
    public static ProcDirectory? TryOpen(string root, bool allowNative = true)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!Directory.Exists(root))
        {
            return null;
        }

        if (!allowNative || !ProcessNative.IsSupported)
        {
            return new ProcDirectory(root, null);
        }

        var stream = DirectoryStreamHandle.TryOpen(root);
        return stream is null ? null : new ProcDirectory(root, stream);
    }

    /// <summary>Replaces <paramref name="processIds"/> with the numeric entries of the root.</summary>
    /// <returns>False when the directory could not be read.</returns>
    public bool TryListProcessIds(List<int> processIds)
    {
        ArgumentNullException.ThrowIfNull(processIds);
        processIds.Clear();
        if (_stream is null)
        {
            return TryListPortable(processIds);
        }

        var directory = _stream.DangerousGetHandle();
        ProcessNative.RewindDir(directory);
        while (true)
        {
            var entry = ProcessNative.ReadDir(directory);
            if (entry is null)
            {
                // readdir returns null at the end and on errors; the import clears errno before the call.
                return Marshal.GetLastPInvokeError() == 0;
            }

            var type = entry[ProcessNative.DirentTypeOffset];
            if (type is ProcessNative.DtDirectory or ProcessNative.DtUnknown &&
                TryParseProcessId(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(
                    entry + ProcessNative.DirentNameOffset), out var pid))
            {
                processIds.Add(pid);
            }
        }
    }

    /// <summary>Opens a per-process file to keep it open across reads. Allocates the handle.</summary>
    public ProcFileStatus TryOpen(int processId, PidFile file, out SafeFileHandle? handle)
    {
        handle = null;
        if (_stream is null)
        {
            try
            {
                handle = File.OpenHandle(PortablePath(processId, file), FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return ProcFileStatus.Ok;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Classify(ex);
            }
        }

        var fd = OpenNative(processId, file, out var status);
        if (fd >= 0)
        {
            handle = new SafeFileHandle(fd, ownsHandle: true);
        }

        return status;
    }

    /// <summary>
    /// Reads the whole file from offset 0 with one <c>pread</c> into <paramref name="buffer"/> (grown when the content
    /// fills it). procfs builds these files in one go, so one read returns all of it.
    /// </summary>
    public static ProcFileStatus Read(SafeFileHandle handle, ref byte[] buffer, out int length)
    {
        ArgumentNullException.ThrowIfNull(handle);
        while (true)
        {
            length = 0;
            int read;
            if (ProcessNative.IsSupported)
            {
                fixed (byte* pointer = buffer)
                {
                    read = (int)ProcessNative.PRead(handle, pointer, (nuint)buffer.Length, 0);
                }

                if (read < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == ProcessNative.EIntr)
                    {
                        continue;
                    }

                    return Classify(errno);
                }
            }
            else
            {
                try
                {
                    read = RandomAccess.Read(handle, buffer, 0);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Classify(ex);
                }
            }

            if (read < buffer.Length)
            {
                length = read;
                return ProcFileStatus.Ok;
            }

            // Filled the buffer: there may be more. Grow once and read again from the start.
            Array.Resize(ref buffer, buffer.Length * 2);
        }
    }

    /// <summary>Opens, reads and closes a per-process file (used when the descriptor budget is spent).</summary>
    public ProcFileStatus ReadOnce(int processId, PidFile file, ref byte[] buffer, out int length)
    {
        length = 0;
        if (_stream is null)
        {
            var status = TryOpen(processId, file, out var handle);
            if (status != ProcFileStatus.Ok)
            {
                return status;
            }

            using (handle)
            {
                return Read(handle!, ref buffer, out length);
            }
        }

        var fd = OpenNative(processId, file, out var openStatus);
        return fd < 0 ? openStatus : ReadAndClose(fd, ref buffer, out length);
    }

    /// <summary>
    /// Reads <c>{proc}/&lt;pid&gt;/fdinfo/&lt;fd&gt;</c> with open-read-close. Needs the same access as the
    /// descriptor list (ptrace read: own processes, all as root).
    /// </summary>
    public ProcFileStatus ReadFdInfo(int processId, int descriptor, ref byte[] buffer, out int length)
    {
        length = 0;
        if (_stream is null)
        {
            var path = Path.Combine(_root, processId.ToString(CultureInfo.InvariantCulture), "fdinfo",
                descriptor.ToString(CultureInfo.InvariantCulture));
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return Read(handle, ref buffer, out length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Classify(ex);
            }
        }

        if (!TryBuildPath(processId, "fdinfo"u8, descriptor))
        {
            return ProcFileStatus.Failed;
        }

        var fd = OpenBuiltPath(out var status);
        return fd < 0 ? status : ReadAndClose(fd, ref buffer, out length);
    }

    /// <summary>
    /// Calls <paramref name="visitor"/> with every open descriptor of a process and the target of its
    /// <c>fd/&lt;n&gt;</c> link (<c>socket:[123]</c>, <c>/dev/dri/renderD128</c>, <c>pipe:[9]</c>, …).
    /// Allocation-free on the native path: <c>openat</c> + <c>fdopendir</c> + <c>readdir</c> + <c>readlinkat</c>.
    /// </summary>
    /// <remarks>
    /// Readable for the caller's own processes (unless non-dumpable) and, as root, all; others give
    /// <see cref="ProcFileStatus.Denied"/>. Cost grows with the descriptor count (one <c>readlinkat</c> each). On the
    /// portable path (fixtures on other operating systems) a regular file stands in for a link: its text is the
    /// target.
    /// </remarks>
    public ProcFileStatus ListDescriptors<TVisitor>(int processId, ref TVisitor visitor)
        where TVisitor : struct, IDescriptorVisitor
    {
        if (_stream is null)
        {
            return ListDescriptorsPortable(processId, ref visitor);
        }

        if (!TryBuildPath(processId, "fd"u8, -1))
        {
            return ProcFileStatus.Failed;
        }

        var fd = OpenBuiltPath(out var status);
        if (fd < 0)
        {
            return status;
        }

        var directory = ProcessNative.FdOpenDir(fd);
        if (directory == 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            _ = ProcessNative.Close(fd);
            return Classify(errno);
        }

        try
        {
            var directoryFd = ProcessNative.DirFd(directory);
            while (true)
            {
                var entry = ProcessNative.ReadDir(directory);
                if (entry is null)
                {
                    // The end, or the process exited while being listed: what was seen stands.
                    return ProcFileStatus.Ok;
                }

                var name = entry + ProcessNative.DirentNameOffset;
                if (!TryParseDescriptor(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name), out var number))
                {
                    continue; // "." and ".."
                }

                nint length;
                fixed (byte* link = _link)
                {
                    length = ProcessNative.ReadLinkAt(directoryFd, name, link, (nuint)_link.Length);
                }

                if (length > 0)
                {
                    // Otherwise the descriptor was closed since readdir (ENOENT): skipped.
                    visitor.Visit(number, _link.AsSpan(0, (int)length));
                }
            }
        }
        finally
        {
            _ = ProcessNative.CloseDir(directory);
        }
    }

    /// <summary>
    /// Reads the link <c>{proc}/&lt;pid&gt;/&lt;name&gt;</c> (such as <c>ns/net</c>). The target is valid until the
    /// next call. Same access rule as the descriptor list.
    /// </summary>
    public ProcFileStatus ReadLink(int processId, ReadOnlySpan<byte> name, out ReadOnlySpan<byte> target)
    {
        target = default;
        if (_stream is null)
        {
            var path = Path.Combine(_root, processId.ToString(CultureInfo.InvariantCulture),
                System.Text.Encoding.UTF8.GetString(name));
            try
            {
                var text = new FileInfo(path).LinkTarget ?? File.ReadAllText(path).Trim();
                target = System.Text.Encoding.UTF8.GetBytes(text);
                return ProcFileStatus.Ok;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Classify(ex);
            }
        }

        if (!TryBuildPath(processId, name, -1))
        {
            return ProcFileStatus.Failed;
        }

        nint length;
        fixed (byte* path = _path)
        fixed (byte* link = _link)
        {
            length = ProcessNative.ReadLinkAt(_directoryFd, path, link, (nuint)_link.Length);
        }

        if (length < 0)
        {
            return Classify(Marshal.GetLastPInvokeError());
        }

        target = _link.AsSpan(0, (int)length);
        return ProcFileStatus.Ok;
    }

    /// <summary>
    /// The number of open descriptors of a process without listing them: since Linux 6.2, <c>stat</c> of
    /// <c>{proc}/&lt;pid&gt;/fd</c> reports it as the size (one <c>statx</c>, no per-descriptor work). Returns -1 when
    /// unknown: older kernels report 0 for a non-empty table, so 0 counts as unknown too, as does any failure. On the
    /// portable path the entries are counted.
    /// </summary>
    public long CountDescriptors(int processId)
    {
        if (_stream is null)
        {
            try
            {
                var count = Directory.EnumerateFileSystemEntries(Path.Combine(_root,
                    processId.ToString(CultureInfo.InvariantCulture), "fd")).LongCount();
                return count > 0 ? count : -1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return -1;
            }
        }

        if (!TryBuildPath(processId, "fd"u8, -1))
        {
            return -1;
        }

        var buffer = stackalloc byte[256];
        int result;
        fixed (byte* path = _path)
        {
            result = ProcessNative.Statx(_directoryFd, path, 0, ProcessNative.StatxSize, buffer);
        }

        if (result != 0)
        {
            return -1;
        }

        var size = *(long*)(buffer + ProcessNative.StatxSizeOffset);
        return size > 0 ? size : -1;
    }

    public void Dispose() => _stream?.Dispose();

    /// <summary>A descriptor number: plain decimal, 0 included.</summary>
    internal static bool TryParseDescriptor(ReadOnlySpan<byte> name, out int descriptor)
    {
        descriptor = 0;
        return !name.IsEmpty && name.Length <= 10 && !name.ContainsAnyExceptInRange((byte)'0', (byte)'9') &&
            Utf8Parser.TryParse(name, out descriptor, out var consumed) && consumed == name.Length;
    }

    private ProcFileStatus ListDescriptorsPortable<TVisitor>(int processId, ref TVisitor visitor)
        where TVisitor : struct, IDescriptorVisitor
    {
        var directory = Path.Combine(_root, processId.ToString(CultureInfo.InvariantCulture), "fd");
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (!int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var number))
                {
                    continue;
                }

                var target = new FileInfo(entry).LinkTarget ?? File.ReadAllText(entry).Trim();
                visitor.Visit(number, System.Text.Encoding.UTF8.GetBytes(target));
            }

            return ProcFileStatus.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Classify(ex);
        }
    }

    private static ProcFileStatus ReadAndClose(int fd, ref byte[] buffer, out int length)
    {
        length = 0;
        try
        {
            while (true)
            {
                int read;
                fixed (byte* pointer = buffer)
                {
                    read = (int)ProcessNative.PRead(fd, pointer, (nuint)buffer.Length, 0);
                }

                if (read < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == ProcessNative.EIntr)
                    {
                        continue;
                    }

                    return Classify(errno);
                }

                if (read < buffer.Length)
                {
                    length = read;
                    return ProcFileStatus.Ok;
                }

                Array.Resize(ref buffer, buffer.Length * 2);
            }
        }
        finally
        {
            _ = ProcessNative.Close(fd);
        }
    }

    /// <summary>True for a plain decimal process id ("1234"); false for "self", "net", "-1", "+1", "01x".</summary>
    internal static bool TryParseProcessId(ReadOnlySpan<byte> name, out int processId)
    {
        processId = 0;
        if (name.IsEmpty || name.Length > 10 || name.ContainsAnyExceptInRange((byte)'0', (byte)'9'))
        {
            return false;
        }

        return Utf8Parser.TryParse(name, out processId, out var consumed) && consumed == name.Length &&
            processId > 0;
    }

    internal static ReadOnlySpan<byte> FileName(PidFile file) => file switch
    {
        PidFile.Stat => "stat"u8,
        PidFile.Statm => "statm"u8,
        PidFile.Status => "status"u8,
        _ => "io"u8,
    };

    private int OpenNative(int processId, PidFile file, out ProcFileStatus status)
    {
        if (!TryBuildPath(processId, FileName(file), -1))
        {
            status = ProcFileStatus.Failed;
            return -1;
        }

        return OpenBuiltPath(out status);
    }

    /// <summary>
    /// Builds "&lt;pid&gt;/&lt;name&gt;[/&lt;number&gt;]" and a NUL in the reused path buffer: relative to the
    /// kept directory stream, no string, no allocation.
    /// </summary>
    private bool TryBuildPath(int processId, ReadOnlySpan<byte> name, int number)
    {
        var path = _path.AsSpan();
        if (!Utf8Formatter.TryFormat(processId, path, out var written))
        {
            return false;
        }

        path[written++] = (byte)'/';
        name.CopyTo(path[written..]);
        written += name.Length;
        if (number >= 0)
        {
            path[written++] = (byte)'/';
            if (!Utf8Formatter.TryFormat(number, path[written..], out var digits))
            {
                return false;
            }

            written += digits;
        }

        path[written] = 0;
        return true;
    }

    private int OpenBuiltPath(out ProcFileStatus status)
    {
        while (true)
        {
            int fd;
            fixed (byte* pointer = _path)
            {
                fd = ProcessNative.OpenAt(_directoryFd, pointer, ProcessNative.OpenReadOnlyCloseOnExec);
            }

            if (fd >= 0)
            {
                status = ProcFileStatus.Ok;
                return fd;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno != ProcessNative.EIntr)
            {
                status = Classify(errno);
                return -1;
            }
        }
    }

    private bool TryListPortable(List<int> processIds)
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                var name = Path.GetFileName(directory);
                if (name.Length is > 0 and <= 10 && !name.AsSpan().ContainsAnyExceptInRange('0', '9') &&
                    int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                {
                    processIds.Add(pid);
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string PortablePath(int processId, PidFile file) => Path.Combine(_root,
        processId.ToString(CultureInfo.InvariantCulture), file switch
        {
            PidFile.Stat => "stat",
            PidFile.Statm => "statm",
            PidFile.Status => "status",
            _ => "io",
        });

    private static ProcFileStatus Classify(int errno) => errno switch
    {
        ProcessNative.ENoEnt or ProcessNative.ESrch => ProcFileStatus.Gone,
        ProcessNative.EAcces or ProcessNative.EPerm => ProcFileStatus.Denied,
        ProcessNative.EMFile or ProcessNative.ENFile => ProcFileStatus.TooManyFiles,
        _ => ProcFileStatus.Failed,
    };

    private static ProcFileStatus Classify(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => ProcFileStatus.Gone,
        UnauthorizedAccessException => ProcFileStatus.Denied,
        _ => ProcFileStatus.Failed,
    };

    /// <summary>Owns a <c>DIR*</c> from <c>opendir</c>.</summary>
    private sealed class DirectoryStreamHandle : SafeHandle
    {
        private DirectoryStreamHandle()
            : base(0, ownsHandle: true)
        {
        }

        public override bool IsInvalid => handle == 0;

        public static DirectoryStreamHandle? TryOpen(string path)
        {
            var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(path) + 1];
            System.Text.Encoding.UTF8.GetBytes(path, bytes);
            var result = new DirectoryStreamHandle();
            fixed (byte* pointer = bytes)
            {
                result.SetHandle(ProcessNative.OpenDir(pointer));
            }

            if (result.IsInvalid)
            {
                result.SetHandleAsInvalid();
                return null;
            }

            return result;
        }

        protected override bool ReleaseHandle() => ProcessNative.CloseDir(handle) == 0;
    }
}
