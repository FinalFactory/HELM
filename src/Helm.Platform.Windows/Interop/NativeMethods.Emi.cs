namespace Helm.Platform.Windows.Interop;

// Interop for the Energy Meter Interface (EMI), from the Windows SDK 10.0.26100 header shared/emi.h. The metadata is a
// variable-length byte stream (EMI_METADATA_V1 / V2 with packed EMI_CHANNEL_V2 entries), so it is parsed by byte
// offset in EnergyMeterMetadata rather than declared as structs. CM_Get_Device_Interface_List*, CreateFileW and
// DeviceIoControl are declared once in NativeMethods.Providers.cs and NativeMethods.Sources.cs.
internal static partial class NativeMethods
{
    /// <summary><c>GUID_DEVICE_ENERGY_METER</c>: the device interface class of energy meters.</summary>
    public static readonly Guid GuidDeviceEnergyMeter = new(0x45bd8344, 0x7ed6, 0x49cf, 0xa4, 0x40, 0xc2, 0x76, 0xc9,
        0x33, 0xb0, 0x53);

    // CTL_CODE(FILE_DEVICE_UNKNOWN = 0x22, 0..3, METHOD_BUFFERED, FILE_READ_ACCESS): readable with GENERIC_READ.
    public const uint IoctlEmiGetVersion = 0x00224000;
    public const uint IoctlEmiGetMetadataSize = 0x00224004;
    public const uint IoctlEmiGetMetadata = 0x00224008;
    public const uint IoctlEmiGetMeasurement = 0x0022400C;

    public const ushort EmiVersionV1 = 1;
    public const ushort EmiVersionV2 = 2;

    /// <summary><c>EMI_MEASUREMENT_UNIT.EmiMeasurementUnitPicowattHours</c>, the only unit the header defines.</summary>
    public const int EmiMeasurementUnitPicowattHours = 0;

    /// <summary><c>EMI_NAME_MAX</c>: characters of the OEM and model names, including the terminator.</summary>
    public const int EmiNameMax = 16;

    /// <summary>
    /// <c>EMI_CHANNEL_MEASUREMENT_DATA</c>: <see cref="AbsoluteEnergy"/> in the channel's unit (picowatt-hours) and
    /// <see cref="AbsoluteTime"/> in 100 ns, both cumulative. V2 returns one per channel, in metadata order.
    /// </summary>
    public struct EmiChannelMeasurementData
    {
        public ulong AbsoluteEnergy;
        public ulong AbsoluteTime;
    }
}
