using System.Runtime.InteropServices;

namespace Helm.Platform.MacOS.Processes;

// Mirrors of the Darwin process structs. Layouts follow apple-oss-distributions/xnu (main): bsd/sys/proc_info.h,
// bsd/sys/resource.h, bsd/sys/sysctl.h with bsd/sys/proc.h (extern_proc) and the Libc pwd.h. Both Apple ABIs
// (arm64, x86_64) are LP64 little-endian with natural alignment, so one mirror serves both. Offsets and sizes are
// pinned by ProcessStructLayoutTests; kinfo_proc offsets also match golang.org/x/sys unix/ztypes_darwin_arm64.go.
#pragma warning disable CA1815 // Native mirrors: value equality is never used.

/// <summary><c>struct proc_bsdinfo</c> (bsd/sys/proc_info.h): 136 bytes. <c>MAXCOMLEN</c> is 16.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ProcBsdInfo
{
    /// <summary><c>SSTOP</c> (bsd/sys/proc.h): stopped by a signal or a debugger.</summary>
    public const uint StatusStopped = 4;

    /// <summary><c>SZOMB</c>: exited, waiting for its parent to collect the status.</summary>
    public const uint StatusZombie = 5;

    /// <summary>A <c>p_stat</c> value (from here or <c>kinfo_proc</c>) in the contract's terms.</summary>
    public static Helm.Core.Processes.ProcessStatus ToStatus(uint stat) => stat switch
    {
        StatusStopped => Helm.Core.Processes.ProcessStatus.Suspended,
        StatusZombie => Helm.Core.Processes.ProcessStatus.Zombie,
        _ => Helm.Core.Processes.ProcessStatus.Running,
    };

    public const int CommLength = 16;
    public const int NameLength = 2 * CommLength;

    public uint Flags;

    /// <summary><c>pbi_status</c>: the <c>p_stat</c> value (SIDL 1 … SZOMB 5).</summary>
    public uint Status;

    public uint ExitStatus;
    public uint Pid;
    public uint ParentPid;
    public uint Uid;
    public uint Gid;
    public uint RealUid;
    public uint RealGid;
    public uint SavedUid;
    public uint SavedGid;
    public uint Reserved;

    /// <summary><c>pbi_comm</c>: executable name cut to 16 bytes, NUL-terminated when shorter.</summary>
    public fixed byte Comm[CommLength];

    /// <summary><c>pbi_name</c>: up to 32 bytes, empty unless the process registered a name.</summary>
    public fixed byte Name[NameLength];

    public uint OpenFiles;
    public uint ProcessGroupId;
    public uint JobControlCount;
    public uint TerminalDevice;
    public uint TerminalProcessGroupId;
    public int Nice;
    public ulong StartSeconds;
    public ulong StartMicroseconds;
}

/// <summary>
/// <c>struct proc_taskinfo</c> (bsd/sys/proc_info.h): 96 bytes. CPU times are in Mach absolute time units: on Apple
/// Silicon 125/3 ns each (24 MHz timebase), on Intel nanoseconds. Convert with <c>mach_timebase_info</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProcTaskInfo
{
    public ulong VirtualSize;
    public ulong ResidentSize;
    public ulong TotalUser;
    public ulong TotalSystem;
    public ulong ThreadsUser;
    public ulong ThreadsSystem;
    public int Policy;
    public int Faults;
    public int PageIns;
    public int CowFaults;
    public int MessagesSent;
    public int MessagesReceived;
    public int SyscallsMach;
    public int SyscallsUnix;
    public int ContextSwitches;
    public int ThreadCount;
    public int RunningThreads;
    public int Priority;
}

/// <summary><c>struct proc_taskallinfo</c> (bsd/sys/proc_info.h), <c>PROC_PIDTASKALLINFO</c>: 232 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProcTaskAllInfo
{
    public ProcBsdInfo Bsd;
    public ProcTaskInfo Task;
}

/// <summary>
/// <c>struct rusage_info_v2</c> (bsd/sys/resource.h), flavor <c>RUSAGE_INFO_V2</c>: 160 bytes. Times in Mach
/// absolute time units, sizes and I/O in bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RusageInfoV2
{
    public fixed byte Uuid[16];
    public ulong UserTime;
    public ulong SystemTime;
    public ulong PackageIdleWakeups;
    public ulong InterruptWakeups;
    public ulong PageIns;
    public ulong WiredSize;
    public ulong ResidentSize;

    /// <summary>
    /// <c>ri_phys_footprint</c>: the memory the process is charged for (dirty private, compressed and IOKit memory):
    /// the "Memory" column of Activity Monitor and HELM's private bytes on macOS.
    /// </summary>
    public ulong PhysicalFootprint;

    public ulong ProcessStartAbsoluteTime;
    public ulong ProcessExitAbsoluteTime;
    public ulong ChildUserTime;
    public ulong ChildSystemTime;
    public ulong ChildPackageIdleWakeups;
    public ulong ChildInterruptWakeups;
    public ulong ChildPageIns;
    public ulong ChildElapsedAbsoluteTime;
    public ulong DiskIoBytesRead;
    public ulong DiskIoBytesWritten;
}

/// <summary>
/// The fields HELM reads of <c>struct kinfo_proc</c> (bsd/sys/sysctl.h): <c>struct extern_proc kp_proc</c> (296 bytes)
/// then <c>struct eproc kp_eproc</c> (352 bytes), 648 bytes in all. <c>sysctl(KERN_PROC_PID)</c> returns it for every
/// process, also other users' ones that <c>proc_pidinfo</c> refuses.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 648)]
internal unsafe struct KinfoProc
{
    public const int CommLength = 17;

    /// <summary><c>kp_proc.p_starttime.tv_sec</c> (in the <c>p_un</c> union at offset 0; user64 timeval).</summary>
    [FieldOffset(0)]
    public long StartSeconds;

    /// <summary><c>kp_proc.p_starttime.tv_usec</c> (<c>__int32_t</c>).</summary>
    [FieldOffset(8)]
    public int StartMicroseconds;

    /// <summary>
    /// <c>kp_proc.p_stat</c> (<c>char</c>): SIDL 1, SRUN 2, SSLEEP 3, SSTOP 4, SZOMB 5 (bsd/sys/proc.h).
    /// </summary>
    [FieldOffset(36)]
    public byte Stat;

    /// <summary><c>kp_proc.p_pid</c>.</summary>
    [FieldOffset(40)]
    public int Pid;

    /// <summary>
    /// <c>kp_proc.p_nice</c> (<c>char</c>), right before <c>p_comm</c>: after <c>p_priority</c> (240) and
    /// <c>p_usrpri</c> (241).
    /// </summary>
    [FieldOffset(242)]
    public sbyte Nice;

    /// <summary><c>kp_proc.p_comm[MAXCOMLEN + 1]</c>.</summary>
    [FieldOffset(243)]
    public fixed byte Comm[CommLength];

    /// <summary><c>kp_eproc.e_ucred.cr_uid</c>: effective user (eproc 296 + e_ucred 120 + 4).</summary>
    [FieldOffset(420)]
    public uint Uid;

    /// <summary><c>kp_eproc.e_ppid</c> (eproc 296 + 264).</summary>
    [FieldOffset(560)]
    public int ParentPid;
}

/// <summary><c>struct mach_timebase_info</c> (osfmk/mach/mach_time.h): nanoseconds = units * numer / denom.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MachTimebaseInfo
{
    public uint Numer;
    public uint Denom;
}

/// <summary><c>struct passwd</c> (Libc include/pwd.h, LP64): 72 bytes. Only the name is read.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Passwd
{
    public byte* Name;
    public byte* Password;
    public uint Uid;
    public uint Gid;
    public long Change;
    public byte* Class;
    public byte* Gecos;
    public byte* Directory;
    public byte* Shell;
    public long Expire;
}
