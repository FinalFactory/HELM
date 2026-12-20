using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Helm.Sensors.Nvml.Tests;

/// <summary>
/// An in-process stand-in for the NVML library: [UnmanagedCallersOnly] functions bound through the same
/// function-pointer path as the real library. Lets tests drive error codes (NOT_SUPPORTED, GPU_IS_LOST, …) that a
/// healthy GPU never returns. State is static, so only <see cref="NvmlFakeTests"/> (one class, run sequentially)
/// may use it.
/// </summary>
internal static unsafe class FakeNvml
{
    public static int InitResult;
    public static int InitCalls;
    public static int ShutdownCalls;
    public static uint DeviceCount;
    public static int CountResult;

    /// <summary>Result of every per-device read unless overridden below.</summary>
    public static int ReadResult;
    public static int FanResult;
    public static int TemperatureVResult;
    public static int TemperatureResult;
    public static int TemperatureVCalls;
    public static int TemperatureCalls;
    public static int MemoryV2Result;
    public static int HandleResult;
    public static int CountCalls;

    /// <summary>Calls of the per-device sensor reads (utilization, memory, temperature, power, clocks, …).</summary>
    public static int ReadCalls;

    public static readonly HashSet<string> MissingExports = [];

    public static void Reset()
    {
        InitResult = NvmlReturn.Success;
        InitCalls = 0;
        ShutdownCalls = 0;
        DeviceCount = 1;
        CountResult = NvmlReturn.Success;
        ReadResult = NvmlReturn.Success;
        FanResult = NvmlReturn.Success;
        TemperatureVResult = NvmlReturn.Success;
        TemperatureResult = NvmlReturn.Success;
        TemperatureVCalls = 0;
        TemperatureCalls = 0;
        MemoryV2Result = NvmlReturn.Success;
        HandleResult = NvmlReturn.Success;
        CountCalls = 0;
        ReadCalls = 0;
        MissingExports.Clear();
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    public static NvmlApi Bind()
    {
        var exports = new Dictionary<string, nint>
        {
            ["nvmlInit_v2"] = (nint)(delegate* unmanaged[Cdecl]<int>)&Init,
            ["nvmlShutdown"] = (nint)(delegate* unmanaged[Cdecl]<int>)&Shutdown,
            ["nvmlErrorString"] = (nint)(delegate* unmanaged[Cdecl]<int, byte*>)&ErrorString,
            ["nvmlSystemGetDriverVersion"] = (nint)(delegate* unmanaged[Cdecl]<byte*, uint, int>)&DriverVersion,
            ["nvmlDeviceGetCount_v2"] = (nint)(delegate* unmanaged[Cdecl]<uint*, int>)&Count,
            ["nvmlDeviceGetHandleByIndex_v2"] = (nint)(delegate* unmanaged[Cdecl]<uint, nint*, int>)&HandleByIndex,
            ["nvmlDeviceGetName"] = (nint)(delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)&Name,
            ["nvmlDeviceGetUUID"] = (nint)(delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)&Uuid,
            ["nvmlDeviceGetPciInfo_v3"] = (nint)(delegate* unmanaged[Cdecl]<nint, NvmlPciInfo*, int>)&PciInfo,
            ["nvmlDeviceGetUtilizationRates"] =
                (nint)(delegate* unmanaged[Cdecl]<nint, NvmlUtilization*, int>)&Utilization,
            ["nvmlDeviceGetMemoryInfo"] = (nint)(delegate* unmanaged[Cdecl]<nint, NvmlMemory*, int>)&Memory,
            ["nvmlDeviceGetMemoryInfo_v2"] = (nint)(delegate* unmanaged[Cdecl]<nint, NvmlMemoryV2*, int>)&MemoryV2,
            ["nvmlDeviceGetTemperatureV"] =
                (nint)(delegate* unmanaged[Cdecl]<nint, NvmlTemperature*, int>)&TemperatureV,
            ["nvmlDeviceGetTemperature"] = (nint)(delegate* unmanaged[Cdecl]<nint, int, uint*, int>)&Temperature,
            ["nvmlDeviceGetPowerUsage"] = (nint)(delegate* unmanaged[Cdecl]<nint, uint*, int>)&PowerUsage,
            ["nvmlDeviceGetTotalEnergyConsumption"] = (nint)(delegate* unmanaged[Cdecl]<nint, ulong*, int>)&Energy,
            ["nvmlDeviceGetClockInfo"] = (nint)(delegate* unmanaged[Cdecl]<nint, int, uint*, int>)&Clock,
            ["nvmlDeviceGetFanSpeed"] = (nint)(delegate* unmanaged[Cdecl]<nint, uint*, int>)&FanSpeed,
            ["nvmlDeviceGetEncoderUtilization"] = (nint)(delegate* unmanaged[Cdecl]<nint, uint*, uint*, int>)&Encoder,
            ["nvmlDeviceGetDecoderUtilization"] = (nint)(delegate* unmanaged[Cdecl]<nint, uint*, uint*, int>)&Decoder,
            ["nvmlDeviceGetPowerManagementLimit"] = (nint)(delegate* unmanaged[Cdecl]<nint, uint*, int>)&PowerLimit,
        };

        var api = NvmlApi.TryBind("fake", name => !MissingExports.Contains(name) &&
            exports.TryGetValue(name, out var address) ? address : 0, out var missing);
        return api ?? throw new InvalidOperationException("Fake NVML lacks " + missing);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Init()
    {
        InitCalls++;
        return InitResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Shutdown()
    {
        ShutdownCalls++;
        return NvmlReturn.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* ErrorString(int result) =>
        // UTF-8 literals live in the image's read-only data, so the pointer stays valid like NVML's static strings.
        result == NvmlReturn.DriverNotLoaded
            ? (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference("Driver Not Loaded\0"u8))
            : (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference("Unknown Error\0"u8));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DriverVersion(byte* buffer, uint length) => Write("591.86"u8, buffer, length);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Count(uint* count)
    {
        CountCalls++;
        *count = DeviceCount;
        return CountResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HandleByIndex(uint index, nint* device)
    {
        *device = (nint)(index + 1);
        return HandleResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Name(nint device, byte* buffer, uint length) => Write("Fake GeForce"u8, buffer, length);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Uuid(nint device, byte* buffer, uint length) =>
        Write(device == 1 ? "GPU-11111111-2222-3333-4444-555555555555"u8 : "GPU-ffffffff-2222-3333-4444-555555555555"u8,
            buffer, length);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PciInfo(nint device, NvmlPciInfo* pci)
    {
        *pci = default;
        // Device n sits on bus n, as "00000000:0n:00.0".
        var busId = "00000000:0?:00.0"u8;
        busId.CopyTo(new Span<byte>(pci->BusId, NvmlPciInfo.BusIdLength));
        pci->BusId[10] = (byte)('0' + device);
        pci->Bus = (uint)device;
        pci->PciDeviceId = 0x268410de;
        pci->PciSubSystemId = 0x16f310de;
        return NvmlReturn.Success;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Utilization(nint device, NvmlUtilization* value)
    {
        ReadCalls++;
        *value = new NvmlUtilization { Gpu = 37, Memory = 12 };
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Memory(nint device, NvmlMemory* value)
    {
        ReadCalls++;
        // v1 "used" is allocated plus reserved memory.
        *value = new NvmlMemory
        {
            Total = 24UL << 30,
            Used = (1UL << 30) + (256UL << 20),
            Free = (23UL << 30) - (256UL << 20),
        };
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int MemoryV2(nint device, NvmlMemoryV2* value)
    {
        ReadCalls++;
        if (value->Version != NvmlMemoryV2.Version2)
        {
            return 25; // NVML_ERROR_ARGUMENT_VERSION_MISMATCH
        }

        value->Total = 24UL << 30;
        value->Reserved = 256UL << 20;
        value->Used = 1UL << 30;
        value->Free = (23UL << 30) - (256UL << 20);
        return MemoryV2Result == NvmlReturn.Success ? ReadResult : MemoryV2Result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TemperatureV(nint device, NvmlTemperature* value)
    {
        TemperatureVCalls++;
        ReadCalls++;
        if (value->Version != NvmlTemperature.Version1 || value->SensorType != NvmlTemperature.SensorGpu)
        {
            return 25; // NVML_ERROR_ARGUMENT_VERSION_MISMATCH
        }

        value->Temperature = 45;
        return TemperatureVResult == NvmlReturn.Success ? ReadResult : TemperatureVResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Temperature(nint device, int sensor, uint* value)
    {
        TemperatureCalls++;
        ReadCalls++;
        *value = 46;
        return TemperatureResult == NvmlReturn.Success ? ReadResult : TemperatureResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PowerUsage(nint device, uint* milliwatts)
    {
        ReadCalls++;
        *milliwatts = 123_456;
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Energy(nint device, ulong* millijoules)
    {
        ReadCalls++;
        *millijoules = 5_000_250;
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clock(nint device, int type, uint* megahertz)
    {
        ReadCalls++;
        *megahertz = type switch
        {
            NvmlClock.Graphics => 2520,
            NvmlClock.Sm => 2535,
            NvmlClock.Memory => 10501,
            _ => 0,
        };
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FanSpeed(nint device, uint* percent)
    {
        ReadCalls++;
        *percent = 30;
        return FanResult == NvmlReturn.Success ? ReadResult : FanResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Encoder(nint device, uint* percent, uint* periodMicroseconds)
    {
        ReadCalls++;
        *percent = 5;
        *periodMicroseconds = 167_000;
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Decoder(nint device, uint* percent, uint* periodMicroseconds)
    {
        ReadCalls++;
        *percent = 7;
        *periodMicroseconds = 167_000;
        return ReadResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PowerLimit(nint device, uint* milliwatts)
    {
        *milliwatts = 450_000;
        return NvmlReturn.Success;
    }

    private static int Write(ReadOnlySpan<byte> text, byte* buffer, uint length)
    {
        if (text.Length + 1 > length)
        {
            return 7; // NVML_ERROR_INSUFFICIENT_SIZE
        }

        text.CopyTo(new Span<byte>(buffer, (int)length));
        buffer[text.Length] = 0;
        return NvmlReturn.Success;
    }
}
