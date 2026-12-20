using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

// Windows Filtering Platform net events (blocked connections) and helpers for firewall rule display. WFP layouts are
// x64 and were checked with MSVC against fwpmtypes.h of SDK 10.0.26100 (tests/…/Firewall/WfpLayoutTests.cs).
internal static partial class NativeMethods
{
    /// <summary>RPC_C_AUTHN_WINNT.</summary>
    public const uint RpcCAuthnWinNt = 10;

    public const uint FwpmNetEventTypeClassifyDrop = 3;
    public const uint FwpIpVersionV4 = 0;
    public const uint FwpIpVersionV6 = 1;

    public const uint FwpmNetEventFlagIpProtocolSet = 0x01;
    public const uint FwpmNetEventFlagLocalAddrSet = 0x02;
    public const uint FwpmNetEventFlagRemoteAddrSet = 0x04;
    public const uint FwpmNetEventFlagLocalPortSet = 0x08;
    public const uint FwpmNetEventFlagRemotePortSet = 0x10;
    public const uint FwpmNetEventFlagAppIdSet = 0x20;
    public const uint FwpmNetEventFlagIpVersionSet = 0x100;

    /// <summary>
    /// msFwpDirection values of classify-drop events as documented for FWPM_NET_EVENT_CLASSIFY_DROP1/2
    /// (FWP_DIRECTION_IN 0x3900, FWP_DIRECTION_OUT 0x3901; the same codes the security audit events 5152/5157 show
    /// as %%14592 / %%14593). The plain FWP_DIRECTION enum (OUTBOUND 0, INBOUND 1) is accepted too.
    /// </summary>
    public const uint MsFwpDirectionIn = 0x3900;

    public const uint MsFwpDirectionOut = 0x3901;

    /// <summary>FWPM_NET_EVENT_ENUM_TEMPLATE0 (32 bytes); no conditions = every event in the time range.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public unsafe struct FwpmNetEventEnumTemplate
    {
        [FieldOffset(0)] public long StartTime;
        [FieldOffset(8)] public long EndTime;
        [FieldOffset(16)] public uint FilterConditionCount;
        [FieldOffset(24)] public void* FilterConditions;
    }

    /// <summary>FWPM_NET_EVENT2 (120 bytes): FWPM_NET_EVENT_HEADER2 (104 bytes), the type and a pointer to the details.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    public unsafe struct FwpmNetEvent2
    {
        /// <summary>FILETIME, UTC.</summary>
        [FieldOffset(0)] public long TimeStamp;

        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public uint IpVersion;
        [FieldOffset(16)] public byte IpProtocol;

        /// <summary>UINT32 in host byte order for IPv4, or 16 bytes for IPv6.</summary>
        [FieldOffset(20)] public fixed byte LocalAddress[16];

        [FieldOffset(36)] public fixed byte RemoteAddress[16];
        [FieldOffset(52)] public ushort LocalPort;
        [FieldOffset(54)] public ushort RemotePort;
        [FieldOffset(56)] public uint ScopeId;

        /// <summary>FWP_BYTE_BLOB appId: size, then a pointer to a null-terminated NT device path (UTF-16).</summary>
        [FieldOffset(64)] public uint AppIdSize;

        [FieldOffset(72)] public byte* AppIdData;
        [FieldOffset(104)] public uint Type;

        /// <summary>FWPM_NET_EVENT_CLASSIFY_DROP2* when <see cref="Type"/> is classify-drop.</summary>
        [FieldOffset(112)] public FwpmNetEventClassifyDrop2* ClassifyDrop;
    }

    /// <summary>FWPM_NET_EVENT_CLASSIFY_DROP2 (56 bytes); the fields HELM shows.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    public struct FwpmNetEventClassifyDrop2
    {
        [FieldOffset(0)] public ulong FilterId;
        [FieldOffset(8)] public ushort LayerId;
        [FieldOffset(24)] public uint MsFwpDirection;
        [FieldOffset(28)] public int IsLoopback;
    }

    [LibraryImport("fwpuclnt.dll")]
    public static unsafe partial uint FwpmEngineOpen0(char* serverName, uint authnService, void* authIdentity,
        void* session, nint* engine);

    [LibraryImport("fwpuclnt.dll")]
    public static partial uint FwpmEngineClose0(nint engine);

    [LibraryImport("fwpuclnt.dll")]
    public static unsafe partial uint FwpmNetEventCreateEnumHandle0(nint engine, FwpmNetEventEnumTemplate* template,
        nint* enumHandle);

    [LibraryImport("fwpuclnt.dll")]
    public static unsafe partial uint FwpmNetEventEnum2(nint engine, nint enumHandle, uint requested,
        FwpmNetEvent2*** entries, uint* returned);

    [LibraryImport("fwpuclnt.dll")]
    public static partial uint FwpmNetEventDestroyEnumHandle0(nint engine, nint enumHandle);

    [LibraryImport("fwpuclnt.dll")]
    public static unsafe partial void FwpmFreeMemory0(void** memory);

    /// <summary>Resolves an indirect string ("@FirewallAPI.dll,-32765", "@{package?ms-resource://…}").</summary>
    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static unsafe partial int SHLoadIndirectString(string source, char* output, uint outputLength,
        void* reserved);

    /// <summary>CP_OEMCP: the console code page of older tools.</summary>
    public const uint CodePageOem = 1;

    [LibraryImport("kernel32.dll")]
    public static unsafe partial int MultiByteToWideChar(uint codePage, uint flags, byte* source, int sourceBytes,
        char* target, int targetChars);

    /// <summary>NT device name of a drive ("C:" → "\Device\HarddiskVolume3"); returns the chars written, 0 on failure.</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    public static unsafe partial uint QueryDosDevice(string deviceName, char* targetPath, uint maxChars);
}
