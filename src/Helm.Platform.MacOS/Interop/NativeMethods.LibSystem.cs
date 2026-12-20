using System.Runtime.InteropServices;

namespace Helm.Platform.MacOS.Interop;

/// <summary>
/// libSystem: Mach host/VM calls, sysctl and notify(3). Signatures follow the XNU headers
/// (<c>osfmk/mach/mach_host.defs</c>, <c>osfmk/mach/vm_map.defs</c>, <c>bsd/sys/sysctl.h</c>) and Libnotify
/// <c>notify.h</c>. Mach ports (<c>mach_port_t</c>, <c>host_t</c>, <c>io_object_t</c>) are 32-bit
/// <c>natural_t</c> on every Apple ABI; <c>vm_address_t</c>, <c>vm_size_t</c> and <c>size_t</c> are pointer sized.
/// </summary>
internal static unsafe partial class NativeMethods
{
    /// <summary>
    /// Absolute path: since macOS 11 the system libraries live only in the dyld shared cache, but dlopen of this
    /// path still resolves there.
    /// </summary>
    public const string LibSystem = "/usr/lib/libSystem.B.dylib";

    public const int KernSuccess = 0;

    /// <summary><c>PROCESSOR_CPU_LOAD_INFO</c> (osfmk/mach/processor_info.h).</summary>
    public const int ProcessorCpuLoadInfo = 2;

    /// <summary><c>CPU_STATE_MAX</c> and the tick indexes (osfmk/mach/machine.h).</summary>
    public const int CpuStateMax = 4;
    public const int CpuStateUser = 0;
    public const int CpuStateSystem = 1;
    public const int CpuStateIdle = 2;
    public const int CpuStateNice = 3;

    /// <summary><c>HOST_VM_INFO64</c> (osfmk/mach/host_info.h).</summary>
    public const int HostVmInfo64 = 4;

    /// <summary><c>NOTIFY_STATUS_OK</c> (Libnotify notify.h).</summary>
    public const uint NotifyStatusOk = 0;

    /// <summary><c>ENOMEM</c> (bsd/sys/errno.h): sysctl output buffer too small.</summary>
    public const int ENoMem = 12;

    /// <summary><c>mach_port_t mach_host_self(void)</c>. Every call adds a send right: call once and cache.</summary>
    [LibraryImport(LibSystem, EntryPoint = "mach_host_self")]
    public static partial uint MachHostSelf();

    [LibraryImport(LibSystem, EntryPoint = "mach_port_deallocate")]
    public static partial int MachPortDeallocate(uint task, uint name);

    /// <summary>
    /// <c>kern_return_t host_processor_info(host_t, processor_flavor_t, natural_t *out_processor_count,
    /// processor_info_array_t *out_processor_info, mach_msg_type_number_t *out_processor_infoCnt)</c>.
    /// The array is out-of-line memory in our task: release it with <see cref="VmDeallocate"/>.
    /// </summary>
    [LibraryImport(LibSystem, EntryPoint = "host_processor_info")]
    public static partial int HostProcessorInfo(uint host, int flavor, uint* processorCount, int** info,
        uint* infoCount);

    /// <summary>
    /// <c>kern_return_t vm_deallocate(vm_map_t target_task, vm_address_t address, vm_size_t size)</c>.
    /// </summary>
    [LibraryImport(LibSystem, EntryPoint = "vm_deallocate")]
    public static partial int VmDeallocate(uint targetTask, nuint address, nuint size);

    /// <summary>
    /// <c>kern_return_t host_statistics64(host_t, host_flavor_t, host_info64_t, mach_msg_type_number_t *count)</c>.
    /// <paramref name="count"/> is in 32-bit integers, in and out.
    /// </summary>
    [LibraryImport(LibSystem, EntryPoint = "host_statistics64")]
    public static partial int HostStatistics64(uint host, int flavor, void* info, uint* count);

    /// <summary>
    /// <c>kern_return_t host_page_size(host_t, vm_size_t *)</c>: the kernel page size (VM statistics unit).
    /// </summary>
    [LibraryImport(LibSystem, EntryPoint = "host_page_size")]
    public static partial int HostPageSize(uint host, nuint* pageSize);

    /// <summary>
    /// <c>int sysctlbyname(const char *, void *oldp, size_t *oldlenp, void *newp, size_t newlen)</c>.
    /// </summary>
    /// <param name="name">NUL-terminated ASCII name.</param>
    [LibraryImport(LibSystem, EntryPoint = "sysctlbyname", SetLastError = true)]
    public static partial int SysctlByName(byte* name, void* oldp, nuint* oldlenp, void* newp, nuint newlen);

    /// <summary>
    /// <c>int sysctl(int *name, u_int namelen, void *oldp, size_t *oldlenp, void *newp, size_t newlen)</c>.
    /// </summary>
    [LibraryImport(LibSystem, EntryPoint = "sysctl", SetLastError = true)]
    public static partial int Sysctl(int* name, uint nameLength, void* oldp, nuint* oldlenp, void* newp,
        nuint newlen);

    /// <summary><c>int sysctlnametomib(const char *name, int *mibp, size_t *sizep)</c>.</summary>
    [LibraryImport(LibSystem, EntryPoint = "sysctlnametomib", SetLastError = true)]
    public static partial int SysctlNameToMib(byte* name, int* mib, nuint* size);

    /// <summary><c>uint32_t notify_register_check(const char *name, int *out_token)</c>.</summary>
    [LibraryImport(LibSystem, EntryPoint = "notify_register_check")]
    public static partial uint NotifyRegisterCheck(byte* name, int* token);

    /// <summary><c>uint32_t notify_get_state(int token, uint64_t *state64)</c>.</summary>
    [LibraryImport(LibSystem, EntryPoint = "notify_get_state")]
    public static partial uint NotifyGetState(int token, ulong* state);

    /// <summary><c>uint32_t notify_cancel(int token)</c>.</summary>
    [LibraryImport(LibSystem, EntryPoint = "notify_cancel")]
    public static partial uint NotifyCancel(int token);
}
