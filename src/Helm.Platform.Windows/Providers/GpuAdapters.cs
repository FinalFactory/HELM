using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Sensors;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers;

/// <summary>What a GPU's component id is built from, most stable first.</summary>
internal enum GpuIdKind : byte
{
    /// <summary>PCI address: merges with vendor providers (NVML) on one component.</summary>
    Pci,

    /// <summary>PnP device instance path (SoC GPUs such as Adreno have no PCI address); stable across restarts.</summary>
    DeviceInstance,

    /// <summary>Vendor, device, subsystem and revision ids; identical cards get a suffix in enumeration order.</summary>
    DeviceIds,

    /// <summary>The adapter LUID: changes every boot and after a driver restart. Last resort only.</summary>
    Luid,
}

/// <summary>Static facts about one display adapter, read once at discovery.</summary>
/// <param name="Luid">Adapter LUID, the key of the performance counter instance names.</param>
/// <param name="Name">Driver description.</param>
/// <param name="Address">PCI location; null for adapters that are not PCI devices or did not report one.</param>
/// <param name="DeviceInstancePath">PnP device instance path (<c>PCI\VEN_10DE&amp;…\4&amp;…</c>), or null.</param>
/// <param name="IsSoftware">Software renderer (Microsoft Basic Render Driver).</param>
/// <param name="IsIndirectDisplay">IddCx virtual display that renders on another adapter.</param>
/// <param name="VendorId">PCI vendor id, or 0 when unknown.</param>
/// <param name="DeviceId">PCI device id.</param>
/// <param name="SubVendorId">PCI subsystem vendor id.</param>
/// <param name="SubSystemId">PCI subsystem id.</param>
/// <param name="RevisionId">PCI revision.</param>
/// <param name="DedicatedVideoMemory">Dedicated memory in bytes.</param>
/// <param name="SharedSystemMemory">Shared system memory in bytes.</param>
/// <param name="DriverVersion">User-mode driver version (<c>32.0.15.9186</c>), or null.</param>
internal sealed record GpuAdapterInfo(
    ulong Luid,
    string Name,
    PciAddress? Address,
    string? DeviceInstancePath,
    bool IsSoftware,
    bool IsIndirectDisplay,
    uint VendorId,
    uint DeviceId,
    uint SubVendorId,
    uint SubSystemId,
    uint RevisionId,
    ulong DedicatedVideoMemory,
    ulong SharedSystemMemory,
    string? DriverVersion)
{
    /// <summary>
    /// A real GPU: not a software renderer and not an indirect display, which mirrors the device ids and memory sizes
    /// of the adapter it renders on and has no engines of its own.
    /// </summary>
    public bool IsHardware => !IsSoftware && !IsIndirectDisplay;

    /// <summary>LUID in the notation of the performance counter instance names: <c>0xHIGH_0xLOW</c>.</summary>
    public string LuidText =>
        string.Create(CultureInfo.InvariantCulture, $"0x{(uint)(Luid >> 32):X8}_0x{(uint)Luid:X8}");

    public GpuIdKind IdKind => Address is not null ? GpuIdKind.Pci
        : DeviceInstancePath is not null ? GpuIdKind.DeviceInstance
        : VendorId != 0 ? GpuIdKind.DeviceIds
        : GpuIdKind.Luid;

    /// <summary>
    /// The component id candidate (see <see cref="IdKind"/>). <see cref="GpuIdKind.DeviceIds"/> ids can repeat for
    /// identical cards; the provider resolves that with <see cref="ComponentIdSet"/>.
    /// </summary>
    public ComponentId ComponentId => IdKind switch
    {
        GpuIdKind.Pci => ComponentIds.GpuByPci(Address!.Value),
        GpuIdKind.DeviceInstance => ComponentIds.GpuByKey(DeviceInstancePath!),
        GpuIdKind.DeviceIds => ComponentIds.GpuByKey(string.Create(CultureInfo.InvariantCulture,
            $"ven_{VendorId:x4}_dev_{DeviceId:x4}_subsys_{SubSystemId:x4}{SubVendorId:x4}_rev_{RevisionId:x2}")),
        _ => ComponentIds.GpuByKey("luid-" + LuidText),
    };

    public string? VendorName => VendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        0x1414 => "Microsoft",
        0x5143 => "Qualcomm",
        _ => null,
    };
}

/// <summary>Text formats around GPU identity. Pure, so testable on any OS.</summary>
internal static class GpuIdentity
{
    private const string EnumKey = @"\Enum\";
    private const string DeviceParameters = @"\Device Parameters";

    /// <summary>
    /// The device instance path from a PnP hardware key such as
    /// <c>\REGISTRY\MACHINE\SYSTEM\ControlSet001\Enum\PCI\VEN_…\4&amp;…\Device Parameters</c>; null for other keys.
    /// </summary>
    internal static string? ParseInstancePath(ReadOnlySpan<char> pnpKey)
    {
        var start = pnpKey.IndexOf(EnumKey, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        var path = pnpKey[(start + EnumKey.Length)..];
        if (path.EndsWith(DeviceParameters, StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^DeviceParameters.Length];
        }

        path = path.Trim('\\');
        return path.IsEmpty || path.IndexOf('\\') <= 0 ? null : path.ToString();
    }

    /// <summary>
    /// Whether a D3DKMT adapter address can be trusted as a PCI location: the device is enumerated by the PCI bus driver,
    /// or its enumerator is unknown. A SoC GPU (ACPI-enumerated) must not become <c>pci-0000:00:00.0</c>.
    /// </summary>
    internal static bool IsPciEnumerated(string? instancePath) =>
        instancePath is null || instancePath.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>D3DKMT_UMD_DRIVER_VERSION</c> as four 16-bit parts, or null when zero.</summary>
    internal static string? FormatDriverVersion(long raw) => raw == 0
        ? null
        : string.Create(CultureInfo.InvariantCulture,
            $"{(raw >> 48) & 0xFFFF}.{(raw >> 32) & 0xFFFF}.{(raw >> 16) & 0xFFFF}.{raw & 0xFFFF}");
}

/// <summary>Enumerates display adapters through the D3DKMT thunks in gdi32 (no elevation, no COM).</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class GpuAdapters
{
    /// <summary>All adapters the kernel graphics stack knows, including software ones; empty on failure.</summary>
    public static IReadOnlyList<GpuAdapterInfo> Enumerate()
    {
        var enumAdapters = default(D3dkmtEnumAdapters2);
        if (D3DKMTEnumAdapters2(&enumAdapters) < 0 || enumAdapters.NumAdapters == 0)
        {
            return [];
        }

        // Adapters can appear between the count query and the read; leave headroom.
        var capacity = enumAdapters.NumAdapters + 4;
        var buffer = new D3dkmtAdapterInfo[capacity];
        fixed (D3dkmtAdapterInfo* adapters = buffer)
        {
            enumAdapters.NumAdapters = capacity;
            enumAdapters.Adapters = adapters;
            if (D3DKMTEnumAdapters2(&enumAdapters) < 0)
            {
                return [];
            }
        }

        var count = (int)Math.Min(enumAdapters.NumAdapters, capacity);
        var result = new List<GpuAdapterInfo>(count);
        for (var i = 0; i < count; i++)
        {
            var adapter = buffer[i];
            try
            {
                result.Add(Describe(adapter));
            }
            finally
            {
                var close = new D3dkmtCloseAdapter { Adapter = adapter.Adapter };
                _ = D3DKMTCloseAdapter(&close);
            }
        }

        return result;
    }

    /// <summary>
    /// Writes the LUIDs of all current adapters into <paramref name="luids"/> without allocating, using
    /// <paramref name="buffer"/> for the native list.
    /// </summary>
    /// <returns>The number of adapters, or -1 when the enumeration failed or did not fit.</returns>
    public static int EnumerateLuids(D3dkmtAdapterInfo[] buffer, Span<ulong> luids)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var enumAdapters = default(D3dkmtEnumAdapters2);
        int status;
        fixed (D3dkmtAdapterInfo* adapters = buffer)
        {
            enumAdapters.NumAdapters = (uint)buffer.Length;
            enumAdapters.Adapters = adapters;
            status = D3DKMTEnumAdapters2(&enumAdapters);
        }

        if (status < 0)
        {
            return -1;
        }

        var count = (int)Math.Min(enumAdapters.NumAdapters, (uint)buffer.Length);
        for (var i = 0; i < count; i++)
        {
            var close = new D3dkmtCloseAdapter { Adapter = buffer[i].Adapter };
            _ = D3DKMTCloseAdapter(&close);
        }

        if (count > luids.Length)
        {
            return -1;
        }

        for (var i = 0; i < count; i++)
        {
            luids[i] = GpuInstanceNames.CombineLuid(buffer[i].LuidHighPart, buffer[i].LuidLowPart);
        }

        return count;
    }

    private static GpuAdapterInfo Describe(in D3dkmtAdapterInfo adapter)
    {
        var handle = adapter.Adapter;
        var luid = GpuInstanceNames.CombineLuid(adapter.LuidHighPart, adapter.LuidLowPart);

        uint type = 0;
        if (!Query(handle, KmtqaiAdapterType, &type, sizeof(uint)))
        {
            type = 0;
        }

        var isSoftware = (type & D3dkmtAdapterTypeSoftwareDevice) != 0;
        var isIndirect = (type & D3dkmtAdapterTypeIndirectDisplayDevice) != 0;
        var instancePath = ReadInstancePath(handle);

        PciAddress? address = null;
        D3dkmtAdapterAddress pci;
        if (Query(handle, KmtqaiAdapterAddress, &pci, (uint)sizeof(D3dkmtAdapterAddress)) &&
            pci.BusNumber <= byte.MaxValue && pci.DeviceNumber <= 31 && pci.FunctionNumber <= 7 &&
            !isSoftware && !isIndirect && GpuIdentity.IsPciEnumerated(instancePath))
        {
            // D3DKMT reports no PCI segment; domain 0 is what every non-VMD system uses.
            address = new PciAddress(0, (byte)pci.BusNumber, (byte)pci.DeviceNumber, (byte)pci.FunctionNumber);
        }

        D3dkmtSegmentSizeInfo segments;
        if (!Query(handle, KmtqaiGetSegmentSize, &segments, (uint)sizeof(D3dkmtSegmentSizeInfo)))
        {
            segments = default;
        }

        var ids = new D3dkmtQueryDeviceIds { PhysicalAdapterIndex = 0 };
        if (!Query(handle, KmtqaiPhysicalAdapterDeviceIds, &ids, (uint)sizeof(D3dkmtQueryDeviceIds)))
        {
            ids = default;
        }

        long driverVersion = 0;
        if (!Query(handle, KmtqaiUmdDriverVersion, &driverVersion, sizeof(long)))
        {
            driverVersion = 0;
        }

        var name = ReadName(handle) ?? "GPU " + luid.ToString("X", CultureInfo.InvariantCulture);
        return new GpuAdapterInfo(luid, name, address, instancePath, isSoftware, isIndirect, ids.VendorId,
            ids.DeviceId, ids.SubVendorId, ids.SubSystemId, ids.RevisionId, segments.DedicatedVideoMemorySize,
            segments.SharedSystemMemorySize, GpuIdentity.FormatDriverVersion(driverVersion));
    }

    /// <summary>The PnP device instance path of physical adapter 0, from its hardware registry key.</summary>
    private static string? ReadInstancePath(uint handle)
    {
        uint length = 0;
        var query = new D3dkmtQueryPhysicalAdapterPnpKey
        {
            PhysicalAdapterIndex = 0,
            PnpKeyType = D3dkmtPnpKeyHardware,
            Destination = null,
            DestinationLength = &length,
        };
        if (!Query(handle, KmtqaiPhysicalAdapterPnpKey, &query, (uint)sizeof(D3dkmtQueryPhysicalAdapterPnpKey)) ||
            length is 0 or > 4096)
        {
            return null;
        }

        var text = (char*)NativeMemory.AllocZeroed(length + 1, sizeof(char));
        try
        {
            var capacity = length + 1;
            query.Destination = text;
            query.DestinationLength = &capacity;
            return Query(handle, KmtqaiPhysicalAdapterPnpKey, &query, (uint)sizeof(D3dkmtQueryPhysicalAdapterPnpKey))
                ? GpuIdentity.ParseInstancePath(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text))
                : null;
        }
        finally
        {
            NativeMemory.Free(text);
        }
    }

    /// <summary>The driver description, else the adapter string from the registry.</summary>
    private static string? ReadName(uint handle)
    {
        var description = (char*)NativeMemory.AllocZeroed(D3dkmtDriverDescriptionLength, sizeof(char));
        try
        {
            if (Query(handle, KmtqaiDriverDescription, description, D3dkmtDriverDescriptionLength * sizeof(char)) &&
                ToString(new ReadOnlySpan<char>(description, D3dkmtDriverDescriptionLength)) is { } text)
            {
                return text;
            }

            // D3DKMT_ADAPTERREGISTRYINFO: AdapterString is the first of four MAX_PATH strings.
            const int registryLength = 4 * D3dkmtAdapterRegistryStringLength;
            new Span<char>(description, registryLength).Clear();
            return Query(handle, KmtqaiAdapterRegistryInfo, description, registryLength * sizeof(char))
                ? ToString(new ReadOnlySpan<char>(description, D3dkmtAdapterRegistryStringLength))
                : null;
        }
        finally
        {
            NativeMemory.Free(description);
        }
    }

    private static string? ToString(ReadOnlySpan<char> buffer)
    {
        var end = buffer.IndexOf('\0');
        var text = (end < 0 ? buffer : buffer[..end]).Trim();
        return text.IsEmpty ? null : text.ToString();
    }

    private static bool Query(uint adapter, int type, void* data, uint size)
    {
        var query = new D3dkmtQueryAdapterInfo
        {
            Adapter = adapter,
            Type = type,
            PrivateDriverData = data,
            PrivateDriverDataSize = size,
        };
        return D3DKMTQueryAdapterInfo(&query) >= 0;
    }
}
