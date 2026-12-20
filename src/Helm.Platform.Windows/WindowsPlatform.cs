using System.Runtime.Versioning;
using Helm.Core.Platform;

namespace Helm.Platform.Windows;

/// <summary>Windows backend: user-mode APIs only (no kernel driver), works without elevation.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPlatform : IPlatformBackend
{
    public string Name => "windows";

    public void Configure(PlatformBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        WindowsSources.Register(builder);
        WindowsProviders.Register(builder);
    }
}
