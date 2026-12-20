using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Providers;

/// <summary>
/// Reads a device's <c>power/runtime_status</c>. Some kernels resume a runtime-suspended GPU to answer a sensor
/// read, which keeps a hybrid laptop's dGPU awake and drains the battery; providers skip suspended devices instead
/// (their values stay unavailable). Sampling thread only.
/// </summary>
internal sealed class RuntimeSuspendProbe : IDisposable
{
    private readonly SysFile _status;

    private RuntimeSuspendProbe(SysFile status) => _status = status;

    /// <summary>Opens the probe for a device directory, or returns null when the device has no runtime PM.</summary>
    public static RuntimeSuspendProbe? TryOpen(string deviceDirectory) =>
        SysFile.TryOpen(Path.Join(deviceDirectory, "power", "runtime_status"), 64) is { } file
            ? new RuntimeSuspendProbe(file)
            : null;

    /// <summary>True when the device is suspended or suspending. Allocation-free.</summary>
    public bool IsSuspended() => _status.TryRead(out var content) && IsSuspended(content);

    /// <summary>Parses <c>runtime_status</c>: active, suspended, suspending, resuming, error, unsupported.</summary>
    public static bool IsSuspended(ReadOnlySpan<byte> content) => Ascii.Trim(content) is var status &&
        (status.SequenceEqual("suspended"u8) || status.SequenceEqual("suspending"u8));

    public void Dispose() => _status.Dispose();
}
