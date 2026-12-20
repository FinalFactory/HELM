using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Interop for the process list and process control. Struct layouts follow 64-bit Windows (phnt / winternl.h);
// tests/Helm.Platform.Windows.Tests/Processes/ProcessStructLayoutTests.cs pins their sizes and offsets.
internal static partial class NativeMethods
{
    // ---- ntdll: process list --------------------------------------------------------------------------------------

    public const int SysInfoClassProcess = 5;
    public const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    public const int StatusBufferOverflow = unchecked((int)0x80000005);

    /// <summary>PROCESSINFOCLASS ProcessCommandLineInformation: a UNICODE_STRING followed by its text (Windows 8.1+).</summary>
    public const int ProcessInfoClassCommandLine = 60;

    /// <summary>
    /// SYSTEM_PROCESS_INFORMATION, x64 layout (0x100 bytes). The SDK's winternl.h hides most fields as "Reserved";
    /// the names follow phnt. Entries are variable length (SYSTEM_THREAD_INFORMATION records follow each one), so
    /// they are walked with <see cref="NextEntryOffset"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemProcessInfo
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;

        /// <summary>Private working set in bytes: resident pages no other process shares (Task Manager's "Memory").</summary>
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;

        /// <summary>FILETIME (UTC, 100 ns since 1601); 0 for the Idle process (System reports boot time).</summary>
        public long CreateTime;

        /// <summary>100 ns, summed over all threads.</summary>
        public long UserTime;

        public long KernelTime;
        public UnicodeString ImageName;
        public int BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public nuint UniqueProcessKey;
        public nuint PeakVirtualSize;
        public nuint VirtualSize;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;

        /// <summary>Private committed bytes, despite the name (what <c>Process.PrivateMemorySize64</c> reports).</summary>
        public nuint PrivatePageCount;

        public long ReadOperationCount;
        public long WriteOperationCount;
        public long OtherOperationCount;

        /// <summary>
        /// Bytes read through ReadFile-style calls on any handle: files, devices, pipes and sockets, not only storage.
        /// </summary>
        public long ReadTransferCount;

        public long WriteTransferCount;
        public long OtherTransferCount;
    }

    /// <summary>
    /// SYSTEM_THREAD_INFORMATION, x64 layout (0x50 bytes; checked against winternl.h of SDK 10.0.26100 with MSVC:
    /// StartAddress 0x20, ClientId 0x28, Priority 0x38, ThreadState 0x44, WaitReason 0x48). <c>NumberOfThreads</c>
    /// of these follow each <see cref="SystemProcessInfo"/> entry directly.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemThreadInfo
    {
        public long KernelTime;
        public long UserTime;
        public long CreateTime;
        public uint WaitTime;
        public nint StartAddress;

        /// <summary>CLIENT_ID.UniqueProcess.</summary>
        public nint UniqueProcess;

        /// <summary>CLIENT_ID.UniqueThread.</summary>
        public nint UniqueThread;

        public int Priority;
        public int BasePriority;
        public uint ContextSwitches;

        /// <summary>KTHREAD_STATE; <see cref="ThreadStateWaiting"/> = 5.</summary>
        public uint ThreadState;

        /// <summary>KWAIT_REASON; <see cref="WaitReasonSuspended"/> = 5.</summary>
        public uint WaitReason;
    }

    public const uint ThreadStateWaiting = 5;
    public const uint WaitReasonSuspended = 5;

    /// <summary>UNICODE_STRING; <see cref="Length"/> is in bytes, the text is not null-terminated.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [LibraryImport("ntdll.dll")]
    public static unsafe partial int NtQueryInformationProcess(nint process, int infoClass, void* info,
        uint length, uint* returnLength);

    // ---- kernel32: process handles --------------------------------------------------------------------------------

    public const uint ProcessTerminate = 0x0001;
    public const uint ProcessSetInformation = 0x0200;
    public const uint ProcessQueryLimitedInformation = 0x1000;

    public const int ErrorAccessDenied = 5;
    public const int ErrorInvalidParameter = 87;

    public const uint IdlePriorityClass = 0x40;
    public const uint BelowNormalPriorityClass = 0x4000;
    public const uint NormalPriorityClass = 0x20;
    public const uint AboveNormalPriorityClass = 0x8000;
    public const uint HighPriorityClass = 0x80;
    public const uint RealtimePriorityClass = 0x100;

    /// <summary>OpenProcess; returns 0 on failure. Close with <see cref="CloseProcessHandle"/>.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseProcessHandle(nint handle);

    /// <summary>All four times are FILETIME values; creation and exit are UTC.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetProcessTimes(nint process, out long creationTime, out long exitTime,
        out long kernelTime, out long userTime);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* name, uint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TerminateProcess(nint process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetPriorityClass(nint process, uint priorityClass);

    /// <summary>Returns 0 on failure.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint GetPriorityClass(nint process);

    // ---- advapi32: process owner ----------------------------------------------------------------------------------

    public const uint TokenQuery = 0x0008;
    public const int TokenInformationClassUser = 1;

    /// <summary>TOKEN_INFORMATION_CLASS TokenElevation: a TOKEN_ELEVATION (one DWORD, nonzero when elevated).</summary>
    public const int TokenInformationClassElevation = 20;

    // ---- kernel32 / user32: process facts for the details --------------------------------------------------------

    /// <summary>PROCESS_INFORMATION_CLASS ProcessMachineTypeInfo (Windows 11): a PROCESS_MACHINE_INFORMATION (8 bytes).</summary>
    public const int ProcessMachineTypeInfo = 9;

    public const ushort ImageFileMachineUnknown = 0;
    public const ushort ImageFileMachineI386 = 0x014C;
    public const ushort ImageFileMachineArm = 0x01C0;
    public const ushort ImageFileMachineThumb = 0x01C2;
    public const ushort ImageFileMachineArmNt = 0x01C4;
    public const ushort ImageFileMachineAmd64 = 0x8664;
    public const ushort ImageFileMachineArm64 = 0xAA64;

    public const uint GuiResourcesGdiObjects = 0;
    public const uint GuiResourcesUserObjects = 1;

    /// <summary>The machine type the process runs as (x64 emulated on Arm64 included). Windows 11 and later.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetProcessInformation(nint process, int informationClass, void* information,
        uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool IsWow64Process2(nint process, ushort* processMachine, ushort* nativeMachine);

    /// <summary>GDI or USER object count of a process; 0 on failure (and for processes without a desktop).</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial uint GetGuiResources(nint process, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool OpenProcessToken(nint process, uint desiredAccess, nint* token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetTokenInformation(nint token, int informationClass, void* information,
        uint length, uint* returnLength);

    [LibraryImport("advapi32.dll")]
    public static unsafe partial uint GetLengthSid(void* sid);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupAccountSidW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool LookupAccountSid(char* systemName, void* sid, char* name, uint* nameLength,
        char* domainName, uint* domainLength, int* use);
}
