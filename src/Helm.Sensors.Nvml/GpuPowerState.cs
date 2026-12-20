using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Sensors;
using Microsoft.Win32.SafeHandles;

namespace Helm.Sensors.Nvml;

/// <summary>
/// Tells whether a GPU is runtime-suspended (powered down by the OS while idle) without waking it. NVML queries on a
/// suspended GPU resume it (reported for <c>nvidia-smi</c> on RTD3 laptops), so the provider skips such a GPU.
/// </summary>
internal interface IGpuPowerState : IDisposable
{
    /// <summary>True while the GPU is suspended or suspending. Called every sample: must not allocate.</summary>
    bool IsSuspended();
}

/// <summary>Where the provider gets <see cref="IGpuPowerState"/> for a GPU; null when the OS offers none.</summary>
internal static class GpuPowerStates
{
    /// <summary>
    /// The platform's power-state probe for the GPU at <paramref name="address"/>, or null when there is none.
    /// </summary>
    /// <remarks>
    /// Linux: <c>/sys/bus/pci/devices/&lt;address&gt;/power/runtime_status</c> (<see cref="SysfsRuntimeStatus"/>).
    /// Windows: not implemented. An Optimus laptop's dGPU enters D3 the same way, and the PnP power data
    /// (<c>CM_Get_DevNode_Property(DEVPKEY_Device_PowerData)</c>, <c>CM_POWER_DATA.PD_MostRecentPowerState</c>) or
    /// <c>D3DKMTQueryAdapterInfo</c> could tell without waking it, but the development machine's desktop RTX 4090
    /// never leaves D0, so neither could be verified; NVML is therefore polled as before on Windows.
    /// </remarks>
    public static IGpuPowerState? Open(PciAddress address) =>
        OperatingSystem.IsLinux() ? SysfsRuntimeStatus.TryOpen(address) : null;
}

/// <summary>
/// Linux runtime PM state from sysfs, kept open and re-read from offset 0 into a fixed buffer (one <c>pread</c>, no
/// allocation). Reading the attribute does not resume the device.
/// </summary>
/// <remarks>
/// Uses <c>pread(2)</c> directly on 64-bit processes: after one <c>pread</c> fails with <c>ENXIO</c>/<c>ESPIPE</c>,
/// <see cref="RandomAccess"/> switches the handle to offset-less <c>read(2)</c> for good, and every later read of a
/// sysfs attribute would return nothing (the same reasoning as the Linux backend's <c>SysFile</c>).
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed partial class SysfsRuntimeStatus : IGpuPowerState
{
    // "unsupported\n" is the longest value (Linux drivers/base/power/sysfs.c, runtime_status_show).
    private readonly byte[] _buffer = new byte[32];
    private readonly SafeFileHandle _handle;

    private SysfsRuntimeStatus(SafeFileHandle handle) => _handle = handle;

    /// <summary>Opens the attribute, or returns null when the device has no runtime PM or is not readable.</summary>
    public static SysfsRuntimeStatus? TryOpen(PciAddress address)
    {
        var path = "/sys/bus/pci/devices/" + address.ToString() + "/power/runtime_status";
        try
        {
            return new SysfsRuntimeStatus(File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <remarks>Unreadable (device removed) counts as awake: NVML then reports the GPU lost and it is rediscovered.
    /// </remarks>
    public bool IsSuspended()
    {
        var read = Environment.Is64BitProcess ? ReadWithLibc() : ReadWithRandomAccess();
        return read > 0 && RuntimeStatusText.IsSuspended(_buffer.AsSpan(0, read));
    }

    public void Dispose() => _handle.Dispose();

    private unsafe int ReadWithLibc()
    {
        const int Eintr = 4;
        fixed (byte* buffer = _buffer)
        {
            while (true)
            {
                var read = PRead(_handle, buffer, (nuint)_buffer.Length, 0);
                if (read >= 0 || Marshal.GetLastPInvokeError() != Eintr)
                {
                    return (int)read;
                }
            }
        }
    }

    private int ReadWithRandomAccess()
    {
        try
        {
            return RandomAccess.Read(_handle, _buffer, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return -1;
        }
    }

    // ssize_t pread(int fd, void *buf, size_t count, off_t offset); off_t is 64-bit in 64-bit processes.
    [LibraryImport("libc", EntryPoint = "pread", SetLastError = true)]
    private static unsafe partial nint PRead(SafeFileHandle fd, byte* buffer, nuint count, long offset);
}

/// <summary>Parses Linux <c>power/runtime_status</c>. Pure, so it is tested on any OS.</summary>
internal static class RuntimeStatusText
{
    /// <summary>
    /// True for <c>suspended</c> and <c>suspending</c>; false for <c>active</c>, <c>resuming</c>, <c>error</c>,
    /// <c>unsupported</c> and anything unknown.
    /// </summary>
    public static bool IsSuspended(ReadOnlySpan<byte> content)
    {
        var status = content.Trim(" \t\r\n\0"u8);
        return status.SequenceEqual("suspended"u8) || status.SequenceEqual("suspending"u8);
    }
}
