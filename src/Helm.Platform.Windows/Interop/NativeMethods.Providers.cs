using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Interop for the Windows sensor providers (GPU adapters via D3DKMT, system activity, battery). Layouts follow the
// Windows SDK 10.0.26100 headers d3dkmthk.h, winnt.h, psapi.h, poclass.h and cfgmgr32.h; all structs are blittable so
// the source generator needs no marshalling.
internal static partial class NativeMethods
{
    // KMTQUERYADAPTERINFOTYPE (d3dkmthk.h).
    public const int KmtqaiGetSegmentSize = 3;
    public const int KmtqaiAdapterAddress = 6;
    public const int KmtqaiAdapterRegistryInfo = 8;
    public const int KmtqaiAdapterType = 15;
    public const int KmtqaiUmdDriverVersion = 18;
    public const int KmtqaiPhysicalAdapterDeviceIds = 31;
    public const int KmtqaiPhysicalAdapterPnpKey = 41;
    public const int KmtqaiDriverDescription = 65;

    /// <summary><c>D3DKMT_PNP_KEY_HARDWARE</c>: the device's <c>Enum\…\Device Parameters</c> key.</summary>
    public const int D3dkmtPnpKeyHardware = 1;

    /// <summary><c>D3DKMT_ADAPTERTYPE.SoftwareDevice</c> bit (Microsoft Basic Render Driver and similar).</summary>
    public const uint D3dkmtAdapterTypeSoftwareDevice = 1u << 2;

    /// <summary>
    /// <c>D3DKMT_ADAPTERTYPE.IndirectDisplayDevice</c> bit: IddCx virtual displays (Parsec, remote desktop tools) that
    /// render on another adapter and report that adapter's device ids.
    /// </summary>
    public const uint D3dkmtAdapterTypeIndirectDisplayDevice = 1u << 6;

    public const int D3dkmtAdapterRegistryStringLength = 260;
    public const int D3dkmtDriverDescriptionLength = 4096;

    /// <summary><c>POWER_INFORMATION_LEVEL.SystemBatteryState</c> (winnt.h).</summary>
    public const int PowerInformationSystemBatteryState = 5;

    /// <summary><c>SYSTEM_INFORMATION_CLASS.SystemPerformanceInformation</c>.</summary>
    public const int SystemPerformanceInformationClass = 2;

    /// <summary>
    /// Byte offsets of the 32-bit counters in <c>SYSTEM_PERFORMANCE_INFORMATION</c>. The SDK (winternl.h) only
    /// declares it as <c>BYTE Reserved1[312]</c>; the field order is the long-stable one used by System Informer
    /// (phnt) and is cross-checked against the PDH counters in the tests.
    /// </summary>
    public const int SpiCommittedPagesOffset = 48;
    public const int SpiCommitLimitOffset = 52;
    public const int SpiPageFaultCountOffset = 60;
    public const int SpiPageReadCountOffset = 80;
    public const int SpiContextSwitchesOffset = 296;
    public const int SpiSystemCallsOffset = 308;
    public const int SpiMinimumLength = 312;

    // ---- Battery devices (cfgmgr32.h, poclass.h) ----------------------------------------------------------------

    /// <summary><c>GUID_DEVICE_BATTERY</c> (poclass.h): the device interface class of battery devices.</summary>
    public static readonly Guid GuidDeviceBattery = new(0x72631e54, 0x78A4, 0x11d0, 0xbc, 0xf7, 0x00, 0xaa, 0x00, 0xb7,
        0xb3, 0x2a);

    public const uint CrSuccess = 0;
    public const uint CrBufferSmall = 0x1A;
    public const uint CmGetDeviceInterfaceListPresent = 0;
    public const uint GenericRead = 0x80000000;

    // CTL_CODE(FILE_DEVICE_BATTERY = 0x29, 0x10 / 0x11, METHOD_BUFFERED, FILE_READ_ACCESS)
    public const uint IoctlBatteryQueryTag = 0x00294040;
    public const uint IoctlBatteryQueryInformation = 0x00294044;

    /// <summary><c>BATTERY_QUERY_INFORMATION_LEVEL.BatteryInformation</c>.</summary>
    public const int BatteryInformationLevel = 0;

    /// <summary><c>BATTERY_CAPACITY_RELATIVE</c>: capacities and rate are unitless, not mWh and mW.</summary>
    public const uint BatteryCapacityRelative = 0x40000000;

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    public static unsafe partial uint CmGetDeviceInterfaceListSize(uint* length, Guid* interfaceClassGuid,
        char* deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW")]
    public static unsafe partial uint CmGetDeviceInterfaceList(Guid* interfaceClassGuid, char* deviceId, char* buffer,
        uint bufferLength, uint flags);

    /// <summary><c>BATTERY_QUERY_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BatteryQueryInformation
    {
        public uint BatteryTag;
        public int InformationLevel;
        public uint AtRate;
    }

    /// <summary><c>BATTERY_INFORMATION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct BatteryInformation
    {
        public uint Capabilities;
        public byte Technology;
        public fixed byte Reserved[3];
        public fixed byte Chemistry[4];
        public uint DesignedCapacity;
        public uint FullChargedCapacity;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
        public uint CriticalBias;
        public uint CycleCount;
    }

    // NtQuerySystemInformation and K32GetPerformanceInfo are declared once, in NativeMethods.Sources.cs.

    [LibraryImport("gdi32.dll")]
    public static unsafe partial int D3DKMTEnumAdapters2(D3dkmtEnumAdapters2* enumAdapters);

    [LibraryImport("gdi32.dll")]
    public static unsafe partial int D3DKMTQueryAdapterInfo(D3dkmtQueryAdapterInfo* queryAdapterInfo);

    [LibraryImport("gdi32.dll")]
    public static unsafe partial int D3DKMTCloseAdapter(D3dkmtCloseAdapter* closeAdapter);

    // Distinct managed name: the domain sources may declare CallNtPowerInformation with another signature.
    [LibraryImport("powrprof.dll", EntryPoint = "CallNtPowerInformation")]
    public static unsafe partial int CallNtPowerInformationBattery(int informationLevel, void* inputBuffer,
        uint inputBufferLength, SystemBatteryState* outputBuffer, uint outputBufferLength);

    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtAdapterInfo
    {
        public uint Adapter;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint NumOfSources;
        public int PrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct D3dkmtEnumAdapters2
    {
        public uint NumAdapters;
        public D3dkmtAdapterInfo* Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct D3dkmtQueryAdapterInfo
    {
        public uint Adapter;
        public int Type;
        public void* PrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtCloseAdapter
    {
        public uint Adapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtAdapterAddress
    {
        public uint BusNumber;
        public uint DeviceNumber;
        public uint FunctionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtSegmentSizeInfo
    {
        public ulong DedicatedVideoMemorySize;
        public ulong DedicatedSystemMemorySize;
        public ulong SharedSystemMemorySize;
    }

    /// <summary><c>D3DKMT_QUERY_DEVICE_IDS</c> with the nested <c>D3DKMT_DEVICE_IDS</c> flattened.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct D3dkmtQueryDeviceIds
    {
        public uint PhysicalAdapterIndex;
        public uint VendorId;
        public uint DeviceId;
        public uint SubVendorId;
        public uint SubSystemId;
        public uint RevisionId;
        public uint BusType;
    }

    /// <summary><c>D3DKMT_QUERY_PHYSICAL_ADAPTER_PNP_KEY</c>; the length is in characters, in and out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct D3dkmtQueryPhysicalAdapterPnpKey
    {
        public uint PhysicalAdapterIndex;
        public int PnpKeyType;
        public char* Destination;
        public uint* DestinationLength;
    }

    /// <summary>
    /// <c>SYSTEM_BATTERY_STATE</c>. Capacities are mWh and <see cref="Rate"/> is mW; the SDK declares Rate as
    /// DWORD, but it is a signed value that is negative while discharging.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SystemBatteryState
    {
        public byte AcOnLine;
        public byte BatteryPresent;
        public byte Charging;
        public byte Discharging;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }
}
