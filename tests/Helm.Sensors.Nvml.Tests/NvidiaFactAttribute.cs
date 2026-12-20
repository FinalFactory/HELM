namespace Helm.Sensors.Nvml.Tests;

/// <summary>A fact that runs only on Windows or Linux, where NVML can exist; it must still pass without an NVIDIA GPU.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NvidiaFactAttribute : FactAttribute
{
    public NvidiaFactAttribute()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Skip = "NVML exists on Windows and Linux only.";
        }
    }
}
