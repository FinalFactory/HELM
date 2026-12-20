namespace Helm.Platform.MacOS.Tests;

/// <summary>A fact that runs only on macOS and is reported as skipped elsewhere.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class MacOSFactAttribute : FactAttribute
{
    public MacOSFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "Runs on macOS only.";
        }
    }
}
