using System.Runtime.InteropServices;
using Helm.Platform.MacOS.Interop;

namespace Helm.Platform.MacOS.Processes;

/// <summary>
/// libproc (<c>libproc.h</c>, part of libSystem), Mach time, getpwuid_r and the BSD process calls. Signatures follow
/// the public headers; <c>pid_t</c>, <c>uid_t</c> and <c>id_t</c> are 32-bit on every Apple ABI.
/// </summary>
internal static unsafe partial class LibProc
{
    public const int EPerm = 1;
    public const int ESrch = 3;
    public const int EAcces = 13;

    /// <summary><c>PROC_ALL_PIDS</c> (bsd/sys/proc_info.h).</summary>
    public const uint ProcAllPids = 1;

    /// <summary><c>PROC_PIDTASKALLINFO</c>.</summary>
    public const int ProcPidTaskAllInfo = 2;

    /// <summary><c>PROC_PIDLISTFDS</c>: the descriptor table as <c>struct proc_fdinfo</c> entries.</summary>
    public const int ProcPidListFds = 1;

    /// <summary><c>PROC_PIDFDSOCKETINFO</c> (flavor of <c>proc_pidfdinfo</c>): <c>struct socket_fdinfo</c>.</summary>
    public const int ProcPidFdSocketInfo = 3;

    /// <summary>
    /// <c>int proc_pidfdinfo(int pid, int fd, int flavor, void *buffer, int buffersize)</c>: bytes filled, 0 or less
    /// on failure. Same-user check as <c>proc_pidinfo</c>.
    /// </summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "proc_pidfdinfo", SetLastError = true)]
    public static partial int ProcPidFdInfo(int pid, int fd, int flavor, void* buffer, int bufferSize);

    /// <summary><c>PROC_PIDPATHINFO_MAXSIZE</c> = 4 * MAXPATHLEN.</summary>
    public const int ProcPidPathMaxSize = 4 * 1024;

    /// <summary><c>RUSAGE_INFO_V2</c> (bsd/sys/resource.h).</summary>
    public const int RusageInfoV2Flavor = 2;

    /// <summary>
    /// <c>CTL_KERN</c>, <c>KERN_PROC</c>, <c>KERN_PROC_PID</c>, <c>KERN_ARGMAX</c>, <c>KERN_PROCARGS2</c>
    /// (bsd/sys/sysctl.h).
    /// </summary>
    public const int CtlKern = 1;
    public const int KernProc = 14;
    public const int KernProcPid = 1;
    public const int KernArgMax = 8;
    public const int KernProcArgs2 = 49;

    public const int SigTerm = 15;
    public const int PrioProcess = 0;

    /// <summary>
    /// <c>int proc_listpids(uint32_t type, uint32_t typeinfo, void *buffer, int buffersize)</c>: bytes filled.
    /// </summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "proc_listpids", SetLastError = true)]
    public static partial int ProcListPids(uint type, uint typeInfo, void* buffer, int bufferSize);

    /// <summary>
    /// <c>int proc_pidinfo(int pid, int flavor, uint64_t arg, void *buffer, int buffersize)</c>: bytes filled, 0 or
    /// less on failure (<c>EPERM</c> for another user's process unless root, <c>ESRCH</c> when gone).
    /// </summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "proc_pidinfo", SetLastError = true)]
    public static partial int ProcPidInfo(int pid, int flavor, ulong arg, void* buffer, int bufferSize);

    /// <summary><c>int proc_pid_rusage(int pid, int flavor, rusage_info_t *buffer)</c>: 0 on success.</summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "proc_pid_rusage", SetLastError = true)]
    public static partial int ProcPidRusage(int pid, int flavor, void* buffer);

    /// <summary>
    /// <c>int proc_pidpath(int pid, void *buffer, uint32_t buffersize)</c>: path length, 0 or less on failure.
    /// </summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "proc_pidpath", SetLastError = true)]
    public static partial int ProcPidPath(int pid, byte* buffer, uint bufferSize);

    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "mach_timebase_info")]
    public static partial int MachTimebaseInfo(MachTimebaseInfo* info);

    /// <summary><c>int getpwuid_r(uid_t, struct passwd *, char *buffer, size_t, struct passwd **result)</c>.</summary>
    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "getpwuid_r")]
    public static partial int GetPwUidR(uint uid, Passwd* passwd, byte* buffer, nuint bufferSize, Passwd** result);

    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "geteuid")]
    public static partial uint GetEffectiveUserId();

    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "kill", SetLastError = true)]
    public static partial int Kill(int pid, int signal);

    [LibraryImport(NativeMethods.LibSystem, EntryPoint = "setpriority", SetLastError = true)]
    public static partial int SetPriority(int which, uint who, int priority);
}
