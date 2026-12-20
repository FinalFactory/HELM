using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Providers.Emi;

/// <summary>
/// One open energy meter device (<c>GUID_DEVICE_ENERGY_METER</c> interface). Opened with read access only, which the
/// EMI IOCTLs require (<c>FILE_READ_ACCESS</c>) and which a standard user has on the in-box PPM meters (verified on
/// Windows 11 26200, Ryzen 9 9950X3D, non-elevated).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class EnergyMeterDevice : IDisposable
{
    // Metadata of real meters is a few hundred bytes; the limit only guards against a broken driver.
    private const uint MaxMetadataSize = 64 * 1024;

    private readonly EmiChannelMeasurementData[] _measurements;
    private nint _handle;

    private EnergyMeterDevice(string path, nint handle, ushort version, EnergyMeterMetadata metadata)
    {
        Path = path;
        _handle = handle;
        Version = version;
        Metadata = metadata;
        _measurements = new EmiChannelMeasurementData[metadata.Channels.Count];
    }

    public string Path { get; }

    public ushort Version { get; }

    public EnergyMeterMetadata Metadata { get; }

    /// <summary>The latest measurement per channel, in metadata order. Valid after a successful <see cref="TryMeasure"/>.</summary>
    public ReadOnlySpan<EmiChannelMeasurementData> Measurements => _measurements;

    /// <summary>Paths of the present energy meter interfaces. Present only: removed CPUs leave stale interfaces.</summary>
    public static List<string> ListPresent() => DeviceInterfaceList.ListPresent(GuidDeviceEnergyMeter);

    /// <summary>Opens a meter and reads its version and metadata.</summary>
    /// <param name="path">Device interface path.</param>
    /// <param name="error">Why the meter cannot be used, when null is returned.</param>
    public static EnergyMeterDevice? TryOpen(string path, out string? error)
    {
        var handle = OpenDeviceHandle(path, GenericRead, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);
        if (handle == InvalidHandleValue)
        {
            error = $"cannot open (Win32 error {Marshal.GetLastPInvokeError()})";
            return null;
        }

        var device = TryDescribe(path, handle, out error);
        if (device is null)
        {
            _ = CloseDeviceHandle(handle);
        }

        return device;
    }

    /// <summary>Reads all channels in one IOCTL. Allocates nothing.</summary>
    public bool TryMeasure()
    {
        var size = (uint)(_measurements.Length * sizeof(EmiChannelMeasurementData));
        uint returned = 0;
        bool ok;
        fixed (EmiChannelMeasurementData* data = _measurements)
        {
            ok = DeviceIoControlRaw(_handle, IoctlEmiGetMeasurement, null, 0, data, size, &returned, 0);
        }

        return ok && returned >= size;
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            _ = CloseDeviceHandle(_handle);
            _handle = 0;
        }
    }

    private static EnergyMeterDevice? TryDescribe(string path, nint handle, out string? error)
    {
        uint returned = 0;
        ushort version = 0;
        if (!DeviceIoControlRaw(handle, IoctlEmiGetVersion, null, 0, &version, sizeof(ushort), &returned, 0) ||
            returned < sizeof(ushort))
        {
            error = $"IOCTL_EMI_GET_VERSION failed (Win32 error {Marshal.GetLastPInvokeError()})";
            return null;
        }

        if (version is not (EmiVersionV1 or EmiVersionV2))
        {
            error = $"unknown EMI version {version}";
            return null;
        }

        uint size = 0;
        if (!DeviceIoControlRaw(handle, IoctlEmiGetMetadataSize, null, 0, &size, sizeof(uint), &returned, 0) ||
            returned < sizeof(uint) || size is 0 or > MaxMetadataSize)
        {
            error = $"IOCTL_EMI_GET_METADATA_SIZE failed or returned {size} bytes";
            return null;
        }

        var buffer = new byte[size];
        bool ok;
        fixed (byte* data = buffer)
        {
            ok = DeviceIoControlRaw(handle, IoctlEmiGetMetadata, null, 0, data, size, &returned, 0);
        }

        if (!ok || !EnergyMeterMetadata.TryParse(buffer.AsSpan(0, (int)Math.Min(returned, size)), version,
                out var metadata) || metadata!.Channels.Count == 0)
        {
            error = "IOCTL_EMI_GET_METADATA failed or returned malformed metadata";
            return null;
        }

        error = null;
        return new EnergyMeterDevice(path, handle, version, metadata);
    }
}

/// <summary>Lists device interfaces through the configuration manager (no SetupAPI, no elevation).</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class DeviceInterfaceList
{
    /// <summary>Paths of the present interfaces of <paramref name="interfaceClass"/>; empty on failure.</summary>
    public static List<string> ListPresent(Guid interfaceClass)
    {
        var paths = new List<string>();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            uint length = 0;
            if (CmGetDeviceInterfaceListSize(&length, &interfaceClass, null, CmGetDeviceInterfaceListPresent) !=
                CrSuccess || length <= 1)
            {
                return paths;
            }

            var buffer = new char[length];
            uint status;
            fixed (char* pointer = buffer)
            {
                status = CmGetDeviceInterfaceList(&interfaceClass, null, pointer, length,
                    CmGetDeviceInterfaceListPresent);
            }

            if (status == CrBufferSmall)
            {
                continue; // An interface arrived between the two calls.
            }

            if (status == CrSuccess)
            {
                MultiString.Split(buffer, paths);
            }

            return paths;
        }

        return paths;
    }
}
