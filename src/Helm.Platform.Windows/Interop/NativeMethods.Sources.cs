using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Interop for the domain sources (CPU, clocks, memory, disks, network, host). Struct layouts follow the Windows SDK
// headers for 64-bit Windows; tests/Helm.Platform.Windows.Tests/Sources/StructLayoutTests.cs pins their sizes and
// the offsets that matter.
internal static partial class NativeMethods
{
    // ---- ntdll: NtQuerySystemInformation ------------------------------------------------------------------------

    public const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    public const int SysInfoClassTimeOfDay = 3;
    public const int SysInfoClassProcessorPerformance = 8;
    public const int SysInfoClassPageFile = 18;
    public const int SysInfoClassFileCache = 21;

    [LibraryImport("ntdll.dll")]
    public static unsafe partial int NtQuerySystemInformation(int infoClass, void* buffer, uint length,
        uint* returnLength);

    /// <summary>The group-aware variant; the input buffer holds the processor group number (USHORT).</summary>
    [LibraryImport("ntdll.dll")]
    public static unsafe partial int NtQuerySystemInformationEx(int infoClass, void* input, uint inputLength,
        void* buffer, uint length, uint* returnLength);

    [LibraryImport("ntdll.dll")]
    public static partial int RtlGetVersion(ref RtlOsVersionInfo versionInfo);

    /// <summary>SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION; times in 100 ns since boot.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemProcessorPerformanceInfo
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
    }

    /// <summary>SYSTEM_TIMEOFDAY_INFORMATION; times are FILETIME (UTC, 100 ns since 1601).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemTimeOfDayInfo
    {
        public long BootTime;
        public long CurrentTime;
        public long TimeZoneBias;
        public uint TimeZoneId;
        public uint Reserved;
        public ulong BootTimeBias;
        public ulong SleepTimeBias;
    }

    /// <summary>
    /// Fixed head of SYSTEM_PAGEFILE_INFORMATION; sizes in pages. Entries are variable length (the file name
    /// follows), so they are walked with <see cref="NextEntryOffset"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemPageFileInfoHead
    {
        public uint NextEntryOffset;
        public uint TotalSize;
        public uint TotalInUse;
        public uint PeakUsage;
    }

    /// <summary>
    /// SYSTEM_FILECACHE_INFORMATION (not in the SDK; layout as in System Informer's phnt). Readable without privileges.
    /// <see cref="CurrentSizeIncludingTransitionInPages"/> equals <c>PERFORMANCE_INFORMATION.SystemCache</c> (checked
    /// in the tests).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemFileCacheInfo
    {
        public nuint CurrentSize;
        public nuint PeakSize;
        public uint PageFaultCount;
        public nuint MinimumWorkingSet;
        public nuint MaximumWorkingSet;
        public nuint CurrentSizeIncludingTransitionInPages;
        public nuint PeakSizeIncludingTransitionInPages;
        public uint TransitionRePurposeCount;
        public uint Flags;
    }

    /// <summary>RTL_OSVERSIONINFOW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct RtlOsVersionInfo
    {
        public uint OsVersionInfoSize;
        public uint MajorVersion;
        public uint MinorVersion;
        public uint BuildNumber;
        public uint PlatformId;
        public fixed char CsdVersion[128];
    }

    // ---- kernel32: processors -------------------------------------------------------------------------------------

    public const ushort AllProcessorGroups = 0xFFFF;
    public const int RelationProcessorCore = 0;
    public const int RelationNumaNode = 1;
    public const int RelationProcessorPackage = 3;

    /// <summary>Windows 11 / Server 2022+: NUMA nodes with every group they span (RelationNumaNode lists only one).</summary>
    public const int RelationNumaNodeEx = 6;
    public const int RelationAll = 0xFFFF;
    public const int ErrorInsufficientBuffer = 122;

    [LibraryImport("kernel32.dll")]
    public static partial ushort GetActiveProcessorGroupCount();

    [LibraryImport("kernel32.dll")]
    public static partial uint GetActiveProcessorCount(ushort groupNumber);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetMaximumProcessorCount(ushort groupNumber);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetLogicalProcessorInformationEx(int relationship, void* buffer,
        ref uint length);

    // ---- kernel32: memory -----------------------------------------------------------------------------------------

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool K32GetPerformanceInfo(ref PerformanceInformation information, uint size);

    /// <summary>MEMORYSTATUSEX.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    /// <summary>PERFORMANCE_INFORMATION; memory figures in pages.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    // ---- kernel32: device handles and IOCTLs ------------------------------------------------------------------------

    public const uint FileShareRead = 0x1;
    public const uint FileShareWrite = 0x2;
    public const uint OpenExisting = 3;
    public const nint InvalidHandleValue = -1;

    // CTL_CODE(IOCTL_DISK_BASE = 7, 0x0008, METHOD_BUFFERED, FILE_ANY_ACCESS)
    public const uint IoctlDiskPerformance = 0x00070020;

    // CTL_CODE(IOCTL_DISK_BASE = 7, 0x0028, METHOD_BUFFERED, FILE_ANY_ACCESS)
    public const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;

    // CTL_CODE(IOCTL_STORAGE_BASE = 0x2D, 0x0500, METHOD_BUFFERED, FILE_ANY_ACCESS)
    public const uint IoctlStorageQueryProperty = 0x002D1400;

    // CTL_CODE(IOCTL_STORAGE_BASE = 0x2D, 0x0305, METHOD_BUFFERED, FILE_ANY_ACCESS)
    public const uint IoctlStorageGetHotplugInfo = 0x002D0C14;

    public const int StorageDeviceProperty = 0;
    public const int PropertyStandardQuery = 0;

    // STORAGE_BUS_TYPE values that matter for double counting.
    public const byte StorageBusTypeVirtual = 0x0E;
    public const byte StorageBusTypeFileBackedVirtual = 0x0F;
    public const byte StorageBusTypeSpaces = 0x10;

    /// <summary>
    /// CreateFileW returning the raw handle, so probing for devices that do not exist allocates nothing
    /// (a SafeFileHandle would be allocated even on failure). Close with <see cref="CloseDeviceHandle"/>.
    /// </summary>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint OpenDeviceHandle(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseDeviceHandle(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool DeviceIoControlRaw(nint device, uint ioControlCode, void* inBuffer,
        uint inBufferSize, void* outBuffer, uint outBufferSize, uint* bytesReturned, nint overlapped);

    /// <summary>DISK_PERFORMANCE. Times in 100 ns; <see cref="QueryTime"/> is system time (FILETIME).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct DiskPerformance
    {
        public long BytesRead;
        public long BytesWritten;
        public long ReadTime;
        public long WriteTime;
        public long IdleTime;
        public uint ReadCount;
        public uint WriteCount;
        public uint QueueDepth;
        public uint SplitCount;
        public long QueryTime;
        public uint StorageDeviceNumber;
        public fixed char StorageManagerName[8];
    }

    /// <summary>STORAGE_PROPERTY_QUERY.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public fixed byte AdditionalParameters[1];
    }

    /// <summary>Fixed head of STORAGE_DEVICE_DESCRIPTOR; string offsets are from its start, 0 = absent.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StorageDeviceDescriptorHead
    {
        public uint Version;
        public uint Size;
        public byte DeviceType;
        public byte DeviceTypeModifier;
        public byte RemovableMedia;
        public byte CommandQueueing;
        public uint VendorIdOffset;
        public uint ProductIdOffset;
        public uint ProductRevisionOffset;
        public uint SerialNumberOffset;
        public int BusType;
        public uint RawPropertiesLength;
    }

    /// <summary>STORAGE_HOTPLUG_INFO (ntddstor.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StorageHotplugInfo
    {
        public uint Size;
        public byte MediaRemovable;
        public byte MediaHotplug;
        public byte DeviceHotplug;
        public byte WriteCacheEnableOverride;
    }

    /// <summary>Head of DISK_GEOMETRY_EX: DISK_GEOMETRY (24 bytes) followed by the disk size in bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DiskGeometryExHead
    {
        public long Cylinders;
        public int MediaType;
        public uint TracksPerCylinder;
        public uint SectorsPerTrack;
        public uint BytesPerSector;
        public long DiskSize;
    }

    // ---- iphlpapi: interfaces -------------------------------------------------------------------------------------

    public const uint IfTypeEthernet = 6;
    public const uint IfTypeLoopback = 24;
    public const uint IfTypeWireless = 71;
    public const uint IfTypeTunnel = 131;
    public const uint IfTypeWwanPp = 243;
    public const uint IfTypeWwanPp2 = 244;
    public const int IfOperStatusUp = 1;
    public const byte IfFlagHardwareInterface = 0x01;
    public const byte IfFlagFilterInterface = 0x02;

    /// <summary>GetIfTable2; the table is allocated by the OS and released with <see cref="FreeMibTable"/>.</summary>
    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetIfTable2(MibIfTable2** table);

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial void FreeMibTable(void* memory);

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetIfEntry2(MibIfRow2* row);

    /// <summary>
    /// Registers <paramref name="callback"/> (<c>PIPINTERFACE_CHANGE_CALLBACK</c>: context, row, notification type) for
    /// IP interface changes. The callback runs on a system thread; cancel with <see cref="CancelMibChangeNotify2"/>.
    /// </summary>
    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint NotifyIpInterfaceChange(ushort family,
        delegate* unmanaged[Stdcall]<void*, void*, int, void> callback, void* callerContext, byte initialNotification,
        nint* notificationHandle);

    /// <summary>Cancels a change notification; waits for callbacks in progress (must not be called from one).</summary>
    [LibraryImport("iphlpapi.dll")]
    public static partial uint CancelMibChangeNotify2(nint notificationHandle);

    /// <summary>Head of MIB_IF_TABLE2; rows start at offset 8 (MIB_IF_ROW2 is 8-byte aligned).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MibIfTable2
    {
        public uint NumEntries;
        public uint Padding;
    }

    /// <summary>
    /// MIB_IF_ROW2 (netioapi.h), 1352 bytes on 64-bit Windows. Only the fields HELM reads are declared; offsets are
    /// taken from the SDK layout (IF_MAX_STRING_SIZE = 256, IF_MAX_PHYS_ADDRESS_LENGTH = 32).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    public unsafe struct MibIfRow2
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(8)] public uint InterfaceIndex;
        [FieldOffset(12)] public Guid InterfaceGuid;
        [FieldOffset(28)] public fixed char Alias[257];
        [FieldOffset(542)] public fixed char Description[257];
        [FieldOffset(1056)] public uint PhysicalAddressLength;
        [FieldOffset(1124)] public uint Mtu;
        [FieldOffset(1128)] public uint Type;
        [FieldOffset(1132)] public int TunnelType;
        [FieldOffset(1136)] public int MediaType;
        [FieldOffset(1140)] public int PhysicalMediumType;
        [FieldOffset(1144)] public int AccessType;
        [FieldOffset(1148)] public int DirectionType;
        [FieldOffset(1152)] public byte InterfaceAndOperStatusFlags;
        [FieldOffset(1156)] public int OperStatus;
        [FieldOffset(1160)] public int AdminStatus;
        [FieldOffset(1164)] public int MediaConnectState;
        [FieldOffset(1168)] public Guid NetworkGuid;
        [FieldOffset(1184)] public int ConnectionType;
        [FieldOffset(1192)] public ulong TransmitLinkSpeed;
        [FieldOffset(1200)] public ulong ReceiveLinkSpeed;
        [FieldOffset(1208)] public ulong InOctets;
        [FieldOffset(1216)] public ulong InUcastPkts;
        [FieldOffset(1224)] public ulong InNUcastPkts;
        [FieldOffset(1232)] public ulong InDiscards;
        [FieldOffset(1240)] public ulong InErrors;
        [FieldOffset(1280)] public ulong OutOctets;
        [FieldOffset(1288)] public ulong OutUcastPkts;
        [FieldOffset(1296)] public ulong OutNUcastPkts;
        [FieldOffset(1304)] public ulong OutDiscards;
        [FieldOffset(1312)] public ulong OutErrors;
        [FieldOffset(1344)] public ulong OutQLen;
    }

    // ---- host -----------------------------------------------------------------------------------------------------

    public const int ComputerNameDnsHostname = 1;

    [LibraryImport("kernel32.dll", EntryPoint = "GetComputerNameExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool GetComputerNameEx(int nameType, char* buffer, ref uint size);

    // ---- powrprof (only used to compare clock APIs in tests) ------------------------------------------------------

    public const int PowerInformationLevelProcessorInformation = 11;

    /// <summary>
    /// CallNtPowerInformation. Named apart from the plain API name because other Windows providers may import the
    /// same entry point with a different signature.
    /// </summary>
    [LibraryImport("powrprof.dll", EntryPoint = "CallNtPowerInformation")]
    public static unsafe partial int CallNtPowerInformationForProcessors(int informationLevel, void* inputBuffer,
        uint inputBufferLength, void* outputBuffer, uint outputBufferLength);

    /// <summary>PROCESSOR_POWER_INFORMATION; clocks in MHz.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessorPowerInformation
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }
}
