using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Helm.Sensors.Nvml;

// Derived from nvml.h. Its license requires this disclaimer and notice in code comments (see THIRD-PARTY-NOTICES.md):
//
// Copyright 1993-2026 NVIDIA Corporation.  All rights reserved.
//
// NOTICE TO USER:
//
// This source code is subject to NVIDIA ownership rights under U.S. and
// international Copyright laws.  Users and possessors of this source code
// are hereby granted a nonexclusive, royalty-free license to use this code
// in individual and commercial software.
//
// NVIDIA MAKES NO REPRESENTATION ABOUT THE SUITABILITY OF THIS SOURCE
// CODE FOR ANY PURPOSE.  IT IS PROVIDED "AS IS" WITHOUT EXPRESS OR
// IMPLIED WARRANTY OF ANY KIND.  NVIDIA DISCLAIMS ALL WARRANTIES WITH
// REGARD TO THIS SOURCE CODE, INCLUDING ALL IMPLIED WARRANTIES OF
// MERCHANTABILITY, NONINFRINGEMENT, AND FITNESS FOR A PARTICULAR PURPOSE.
// IN NO EVENT SHALL NVIDIA BE LIABLE FOR ANY SPECIAL, INDIRECT, INCIDENTAL,
// OR CONSEQUENTIAL DAMAGES, OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS
// OF USE, DATA OR PROFITS,  WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE
// OR OTHER TORTIOUS ACTION,  ARISING OUT OF OR IN CONNECTION WITH THE USE
// OR PERFORMANCE OF THIS SOURCE CODE.
//
// U.S. Government End Users.   This source code is a "commercial item" as
// that term is defined at  48 C.F.R. 2.101 (OCT 1995), consisting  of
// "commercial computer  software"  and "commercial computer software
// documentation" as such terms are  used in 48 C.F.R. 12.212 (SEPT 1995)
// and is provided to the U.S. Government only as a commercial end item.
// Consistent with 48 C.F.R.12.212 and 48 C.F.R. 227.7202-1 through
// 227.7202-4 (JUNE 1995), all U.S. Government End Users acquire the
// source code with only those rights set forth herein.
//
// Any use of this source code in individual and commercial software must
// include, in the user documentation and internal comments to the code,
// the above Disclaimer and U.S. Government End Users Notice.

// Signatures, enum values and struct layouts follow nvml.h (NVML API version 13), as published in
// https://github.com/NVIDIA/go-nvml/blob/main/gen/nvml/nvml.h and the NVML API reference
// https://docs.nvidia.com/deploy/nvml-api/. Every function returns nvmlReturn_t (a C enum, int-sized) and uses the
// C calling convention; nvmlDevice_t is an opaque pointer.

/// <summary>The <c>nvmlReturn_t</c> values this provider reacts to.</summary>
internal static class NvmlReturn
{
    public const int Success = 0;
    public const int NotSupported = 3;
    public const int NoPermission = 4;
    public const int DriverNotLoaded = 9;
    public const int GpuIsLost = 15;
    public const int Unknown = 999;
}

/// <summary><c>nvmlClockType_t</c>.</summary>
internal static class NvmlClock
{
    public const int Graphics = 0;
    public const int Sm = 1;
    public const int Memory = 2;
}

/// <summary><c>nvmlPciInfo_t</c> as filled by <c>nvmlDeviceGetPciInfo_v3</c>. 68 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NvmlPciInfo
{
    /// <summary>NVML_DEVICE_PCI_BUS_ID_BUFFER_V2_SIZE.</summary>
    public const int LegacyBusIdLength = 16;

    /// <summary>NVML_DEVICE_PCI_BUS_ID_BUFFER_SIZE.</summary>
    public const int BusIdLength = 32;

    public fixed byte BusIdLegacy[LegacyBusIdLength];
    public uint Domain;
    public uint Bus;
    public uint Device;

    /// <summary>Device id in the upper 16 bits, vendor id in the lower 16 bits.</summary>
    public uint PciDeviceId;
    public uint PciSubSystemId;

    /// <summary>"domain:bus:device.function", for example <c>00000000:01:00.0</c>, NUL-terminated.</summary>
    public fixed byte BusId[BusIdLength];
}

/// <summary><c>nvmlUtilization_t</c>: percent of the last sample period.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlUtilization
{
    public uint Gpu;
    public uint Memory;
}

/// <summary><c>nvmlMemory_t</c> (v1), in bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlMemory
{
    public ulong Total;
    public ulong Free;
    public ulong Used;
}

/// <summary>
/// <c>nvmlMemory_v2_t</c> for <c>nvmlDeviceGetMemoryInfo_v2</c>, in bytes. Natural alignment puts 4 bytes of padding
/// after <see cref="Version"/>: 40 bytes. Unlike v1, <see cref="Used"/> is allocated memory only; the memory the
/// driver and firmware set aside is <see cref="Reserved"/> (v1 <c>used</c> is the sum of both).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlMemoryV2
{
    /// <summary>
    /// <c>nvmlMemory_v2</c> = <c>NVML_STRUCT_VERSION(Memory, 2)</c> = sizeof(nvmlMemory_v2_t) | (2 &lt;&lt; 24).
    /// </summary>
    public const uint Version2 = 40u | (2u << 24);

    public uint Version;
    public ulong Total;
    public ulong Reserved;
    public ulong Free;
    public ulong Used;
}

/// <summary><c>nvmlTemperature_v1_t</c> for <c>nvmlDeviceGetTemperatureV</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlTemperature
{
    /// <summary><c>NVML_STRUCT_VERSION(Temperature, 1)</c> = sizeof(nvmlTemperature_v1_t) | (1 &lt;&lt; 24).</summary>
    public const uint Version1 = 12u | (1u << 24);

    /// <summary><c>NVML_TEMPERATURE_GPU</c>: the GPU die.</summary>
    public const int SensorGpu = 0;

    public uint Version;
    public int SensorType;
    public int Temperature;
}

/// <summary>
/// The NVML entry points HELM uses, bound as unmanaged function pointers from a dynamically loaded library
/// (AOT-safe: no <c>DllImport</c>, no delegate marshalling). Optional entry points are null when the driver is too
/// old to export them.
/// </summary>
/// <remarks>
/// The library stays loaded for the life of the process once bound: <c>nvmlInit</c>/<c>nvmlShutdown</c> are
/// reference-counted by NVML itself, and unloading a driver library under live handles gains nothing.
/// </remarks>
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
internal sealed unsafe class NvmlApi
{
    /// <summary>NVML_SYSTEM_DRIVER_VERSION_BUFFER_SIZE.</summary>
    public const int DriverVersionLength = 80;

    /// <summary>NVML_DEVICE_NAME_V2_BUFFER_SIZE.</summary>
    public const int NameLength = 96;

    /// <summary>NVML_DEVICE_UUID_V2_BUFFER_SIZE.</summary>
    public const int UuidLength = 96;

    // Required.
    public readonly delegate* unmanaged[Cdecl]<int> InitV2;
    public readonly delegate* unmanaged[Cdecl]<int> Shutdown;
    public readonly delegate* unmanaged[Cdecl]<uint*, int> DeviceGetCountV2;
    public readonly delegate* unmanaged[Cdecl]<uint, nint*, int> DeviceGetHandleByIndexV2;

    // Optional: null when not exported.
    public readonly delegate* unmanaged[Cdecl]<int, byte*> ErrorString;
    public readonly delegate* unmanaged[Cdecl]<byte*, uint, int> SystemGetDriverVersion;
    public readonly delegate* unmanaged[Cdecl]<nint, byte*, uint, int> DeviceGetName;
    public readonly delegate* unmanaged[Cdecl]<nint, byte*, uint, int> DeviceGetUuid;
    public readonly delegate* unmanaged[Cdecl]<nint, NvmlPciInfo*, int> DeviceGetPciInfoV3;
    public readonly delegate* unmanaged[Cdecl]<nint, NvmlUtilization*, int> DeviceGetUtilizationRates;
    public readonly delegate* unmanaged[Cdecl]<nint, NvmlMemory*, int> DeviceGetMemoryInfo;
    public readonly delegate* unmanaged[Cdecl]<nint, NvmlMemoryV2*, int> DeviceGetMemoryInfoV2;
    public readonly delegate* unmanaged[Cdecl]<nint, NvmlTemperature*, int> DeviceGetTemperatureV;
    public readonly delegate* unmanaged[Cdecl]<nint, int, uint*, int> DeviceGetTemperature;
    public readonly delegate* unmanaged[Cdecl]<nint, uint*, int> DeviceGetPowerUsage;
    public readonly delegate* unmanaged[Cdecl]<nint, ulong*, int> DeviceGetTotalEnergyConsumption;
    public readonly delegate* unmanaged[Cdecl]<nint, int, uint*, int> DeviceGetClockInfo;
    public readonly delegate* unmanaged[Cdecl]<nint, uint*, int> DeviceGetFanSpeed;
    public readonly delegate* unmanaged[Cdecl]<nint, uint*, uint*, int> DeviceGetEncoderUtilization;
    public readonly delegate* unmanaged[Cdecl]<nint, uint*, uint*, int> DeviceGetDecoderUtilization;
    public readonly delegate* unmanaged[Cdecl]<nint, uint*, int> DeviceGetPowerManagementLimit;

    private NvmlApi(string source, Func<string, nint> resolve)
    {
        Source = source;
        InitV2 = (delegate* unmanaged[Cdecl]<int>)resolve("nvmlInit_v2");
        Shutdown = (delegate* unmanaged[Cdecl]<int>)resolve("nvmlShutdown");
        DeviceGetCountV2 = (delegate* unmanaged[Cdecl]<uint*, int>)resolve("nvmlDeviceGetCount_v2");
        DeviceGetHandleByIndexV2 = (delegate* unmanaged[Cdecl]<uint, nint*, int>)resolve(
            "nvmlDeviceGetHandleByIndex_v2");

        ErrorString = (delegate* unmanaged[Cdecl]<int, byte*>)resolve("nvmlErrorString");
        SystemGetDriverVersion = (delegate* unmanaged[Cdecl]<byte*, uint, int>)resolve("nvmlSystemGetDriverVersion");
        DeviceGetName = (delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)resolve("nvmlDeviceGetName");
        DeviceGetUuid = (delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)resolve("nvmlDeviceGetUUID");
        DeviceGetPciInfoV3 = (delegate* unmanaged[Cdecl]<nint, NvmlPciInfo*, int>)resolve("nvmlDeviceGetPciInfo_v3");
        DeviceGetUtilizationRates = (delegate* unmanaged[Cdecl]<nint, NvmlUtilization*, int>)resolve(
            "nvmlDeviceGetUtilizationRates");
        DeviceGetMemoryInfo = (delegate* unmanaged[Cdecl]<nint, NvmlMemory*, int>)resolve("nvmlDeviceGetMemoryInfo");
        DeviceGetMemoryInfoV2 = (delegate* unmanaged[Cdecl]<nint, NvmlMemoryV2*, int>)resolve(
            "nvmlDeviceGetMemoryInfo_v2");
        DeviceGetTemperatureV = (delegate* unmanaged[Cdecl]<nint, NvmlTemperature*, int>)resolve(
            "nvmlDeviceGetTemperatureV");
        DeviceGetTemperature = (delegate* unmanaged[Cdecl]<nint, int, uint*, int>)resolve("nvmlDeviceGetTemperature");
        DeviceGetPowerUsage = (delegate* unmanaged[Cdecl]<nint, uint*, int>)resolve("nvmlDeviceGetPowerUsage");
        DeviceGetTotalEnergyConsumption = (delegate* unmanaged[Cdecl]<nint, ulong*, int>)resolve(
            "nvmlDeviceGetTotalEnergyConsumption");
        DeviceGetClockInfo = (delegate* unmanaged[Cdecl]<nint, int, uint*, int>)resolve("nvmlDeviceGetClockInfo");
        DeviceGetFanSpeed = (delegate* unmanaged[Cdecl]<nint, uint*, int>)resolve("nvmlDeviceGetFanSpeed");
        DeviceGetEncoderUtilization = (delegate* unmanaged[Cdecl]<nint, uint*, uint*, int>)resolve(
            "nvmlDeviceGetEncoderUtilization");
        DeviceGetDecoderUtilization = (delegate* unmanaged[Cdecl]<nint, uint*, uint*, int>)resolve(
            "nvmlDeviceGetDecoderUtilization");
        DeviceGetPowerManagementLimit = (delegate* unmanaged[Cdecl]<nint, uint*, int>)resolve(
            "nvmlDeviceGetPowerManagementLimit");
    }

    /// <summary>Where the library was loaded from, for diagnostics.</summary>
    public string Source { get; }

    /// <summary>
    /// Library names to try, in order. Windows uses absolute paths (System32 first, where current drivers install
    /// NVML, then the older NVSMI folder) so a planted <c>nvml.dll</c> next to the executable or in the working
    /// directory is never picked up by the DLL search order. Linux relies on the loader cache, which is where the
    /// driver package registers <c>libnvidia-ml.so.1</c>.
    /// </summary>
    public static IReadOnlyList<string> DefaultCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            var candidates = new List<string> { Path.Combine(Environment.SystemDirectory, "nvml.dll") };
            var programFiles = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(programFiles))
            {
                programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            }

            if (!string.IsNullOrEmpty(programFiles))
            {
                candidates.Add(Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", "nvml.dll"));
            }

            return candidates;
        }

        return ["libnvidia-ml.so.1"];
    }

    /// <summary>Loads the first candidate that exists and exports the required entry points.</summary>
    /// <param name="candidates">Library paths or names, tried in order.</param>
    /// <param name="error">Why nothing was bound, when the result is null.</param>
    public static NvmlApi? TryLoad(IEnumerable<string> candidates, out string? error)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        error = null;
        foreach (var candidate in candidates)
        {
            if (!NativeLibrary.TryLoad(candidate, out var handle))
            {
                continue;
            }

            var api = TryBind(candidate,
                name => NativeLibrary.TryGetExport(handle, name, out var address) ? address : 0, out var missing);
            if (api is not null)
            {
                return api;
            }

            NativeLibrary.Free(handle);
            error = $"{candidate} does not export {missing}";
        }

        return null;
    }

    /// <summary>Binds entry points through <paramref name="resolve"/> (export name to address, 0 if missing).</summary>
    /// <returns>Null when a required entry point is missing; <paramref name="missing"/> names it.</returns>
    public static NvmlApi? TryBind(string source, Func<string, nint> resolve, out string? missing)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        var api = new NvmlApi(source, resolve);
        missing = api.InitV2 == null ? "nvmlInit_v2"
            : api.Shutdown == null ? "nvmlShutdown"
            : api.DeviceGetCountV2 == null ? "nvmlDeviceGetCount_v2"
            : api.DeviceGetHandleByIndexV2 == null ? "nvmlDeviceGetHandleByIndex_v2"
            : null;
        return missing is null ? api : null;
    }

    /// <summary>NVML's text for a return code. Allocates: for diagnostics only, never on the sampling path.</summary>
    public string Describe(int result)
    {
        var text = ErrorString == null ? null : Marshal.PtrToStringUTF8((nint)ErrorString(result));
        return string.IsNullOrEmpty(text)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"NVML error {result}")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{text} ({result})");
    }

    /// <summary>Decodes a NUL-terminated UTF-8 buffer filled by NVML.</summary>
    public static string DecodeString(ReadOnlySpan<byte> buffer)
    {
        var end = buffer.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? buffer : buffer[..end]).Trim();
    }
}
