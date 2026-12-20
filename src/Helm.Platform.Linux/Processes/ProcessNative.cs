using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Helm.Platform.Linux.Processes;

/// <summary>
/// The C library calls the process source and process control need. "libc" is mapped by the runtime to the real C
/// library (glibc <c>libc.so.6</c>, musl). Only valid in 64-bit Linux processes: <c>off_t</c>, <c>rlim_t</c> and the
/// <c>struct dirent</c> layout used by <see cref="DirentNameOffset"/> are the LP64 ones. Like <c>SysFile</c>, callers
/// check <see cref="IsSupported"/> at run time instead of carrying <c>SupportedOSPlatform</c>, because the same code
/// also runs the portable fixture path on other operating systems.
/// </summary>
internal static unsafe partial class ProcessNative
{
    public const int EPerm = 1;
    public const int ENoEnt = 2;
    public const int ESrch = 3;
    public const int EIntr = 4;
    public const int EAcces = 13;
    public const int ENFile = 23;
    public const int EMFile = 24;
    public const int ENoSys = 38;

    /// <summary><c>O_RDONLY | O_CLOEXEC</c> (asm-generic/fcntl.h; same value on x86_64 and arm64).</summary>
    public const int OpenReadOnlyCloseOnExec = 0x80000;

    /// <summary><c>_SC_CLK_TCK</c> (glibc and musl <c>unistd.h</c>).</summary>
    public const int ScClockTicks = 2;

    /// <summary><c>RLIMIT_NOFILE</c> (asm-generic/resource.h; x86_64 and arm64).</summary>
    public const int RLimitNoFile = 7;

    public const int SigTerm = 15;

    /// <summary><c>PRIO_PROCESS</c>: <c>who</c> is a thread id on Linux (nice is per thread).</summary>
    public const int PrioProcess = 0;

    /// <summary>
    /// <c>offsetof(struct dirent, d_name)</c> on 64-bit glibc and musl: <c>ino_t d_ino</c> (8), <c>off_t d_off</c> (8),
    /// <c>unsigned short d_reclen</c> (2), <c>unsigned char d_type</c> (1), then the name.
    /// </summary>
    public const int DirentNameOffset = 19;

    /// <summary><c>offsetof(struct dirent, d_type)</c>.</summary>
    public const int DirentTypeOffset = 18;

    public const byte DtUnknown = 0;
    public const byte DtDirectory = 4;

    /// <summary>True where these imports are valid: 64-bit Linux.</summary>
    public static bool IsSupported => OperatingSystem.IsLinux() && Environment.Is64BitProcess;

    [LibraryImport("libc", EntryPoint = "opendir", SetLastError = true)]
    public static partial nint OpenDir(byte* path);

    [LibraryImport("libc", EntryPoint = "rewinddir")]
    public static partial void RewindDir(nint directory);

    /// <summary>Returns the next entry, or null at the end and on errors (errno tells them apart).</summary>
    [LibraryImport("libc", EntryPoint = "readdir", SetLastError = true)]
    public static partial byte* ReadDir(nint directory);

    [LibraryImport("libc", EntryPoint = "closedir")]
    public static partial int CloseDir(nint directory);

    /// <summary>The descriptor of an open directory stream, for <see cref="OpenAt"/>.</summary>
    [LibraryImport("libc", EntryPoint = "dirfd")]
    public static partial int DirFd(nint directory);

    /// <summary>
    /// <c>int openat(int dirfd, const char *path, int flags, ...)</c>. The C function is variadic, but the optional
    /// <c>mode</c> is only read with <c>O_CREAT</c>/<c>O_TMPFILE</c>, which HELM never passes, and integer arguments
    /// are passed in the same registers either way on x86_64 and arm64 Linux.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true)]
    public static partial int OpenAt(int directoryFd, byte* path, int flags);

    /// <summary><c>DIR *fdopendir(int fd)</c>: takes ownership of <paramref name="fd"/> on success.</summary>
    [LibraryImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
    public static partial nint FdOpenDir(int fd);

    /// <summary>
    /// <c>ssize_t readlinkat(int dirfd, const char *path, char *buffer, size_t size)</c>: the target, not
    /// NUL-terminated, cut at <paramref name="size"/>.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "readlinkat", SetLastError = true)]
    public static partial nint ReadLinkAt(int directoryFd, byte* path, byte* buffer, nuint size);

    /// <summary><c>STATX_SIZE</c> (linux/stat.h).</summary>
    public const uint StatxSize = 0x200;

    /// <summary>
    /// <c>offsetof(struct statx, stx_size)</c>: the struct is the same on every architecture (256 bytes).
    /// </summary>
    public const int StatxSizeOffset = 40;

    /// <summary>
    /// <c>int statx(int dirfd, const char *path, int flags, unsigned int mask, struct statx *buffer)</c>: glibc 2.28+,
    /// Linux 4.11+.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
    public static partial int Statx(int directoryFd, byte* path, int flags, uint mask, byte* buffer);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "pread", SetLastError = true)]
    public static partial nint PRead(SafeFileHandle fd, byte* buffer, nuint count, long offset);

    [LibraryImport("libc", EntryPoint = "pread", SetLastError = true)]
    public static partial nint PRead(int fd, byte* buffer, nuint count, long offset);

    [LibraryImport("libc", EntryPoint = "close")]
    public static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "sysconf")]
    public static partial nint SysConf(int name);

    /// <summary><c>int getrlimit(int resource, struct rlimit *rlim)</c>; <c>rlim</c> is two 64-bit values.</summary>
    [LibraryImport("libc", EntryPoint = "getrlimit", SetLastError = true)]
    public static partial int GetRLimit(int resource, ulong* limits);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    public static partial int Kill(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "setpriority", SetLastError = true)]
    public static partial int SetPriority(int which, uint who, int priority);

    /// <summary><c>int pidfd_open(pid_t, unsigned int flags)</c>: glibc 2.36+, Linux 5.3+.</summary>
    [LibraryImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    public static partial int PidFdOpen(int pid, uint flags);

    /// <summary>
    /// <c>int pidfd_send_signal(int pidfd, int sig, siginfo_t *info, unsigned int flags)</c>: glibc 2.36+.
    /// </summary>
    [LibraryImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    public static partial int PidFdSendSignal(int pidFd, int signal, void* info, uint flags);
}
