namespace Helm.Core.Platform;

/// <summary>
/// A unit the user can switch on or off in the settings (Modules section): a group of sensor providers such as
/// "NVIDIA GPUs (NVML)" or "Linux hardware monitors". Ids are stable and persisted in the settings file.
/// </summary>
/// <param name="Id">Stable lower-case dotted id, for example <c>nvml</c>, <c>windows.gpu</c>, <c>cpu</c>.</param>
/// <param name="Name">Display name.</param>
/// <param name="Description">One or two sentences: what the module adds and what it needs.</param>
/// <param name="DefaultEnabled">Whether the module is on when the settings do not mention it.</param>
/// <param name="RequiresRestartToUnload">
/// True when switching the module off releases its sensors at once but part of its cost stays until HELM restarts
/// (a native library that cannot be unloaded, such as NVML). The UI then offers "Apply" and "Restart and apply".
/// </param>
/// <param name="Cost">Measured or expected cost shown next to the switch, for example "~14 MiB memory", or null.</param>
public sealed record ModuleInfo(
    string Id,
    string Name,
    string Description,
    bool DefaultEnabled = true,
    bool RequiresRestartToUnload = false,
    string? Cost = null)
{
    /// <summary>Module ids of the standard providers built on the platform's domain sources.</summary>
    public static class StandardIds
    {
        public const string Cpu = "cpu";
        public const string Memory = "memory";
        public const string Disk = "disk";
        public const string Network = "network";
    }
}
