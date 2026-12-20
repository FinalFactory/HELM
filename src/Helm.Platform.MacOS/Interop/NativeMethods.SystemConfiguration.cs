using System.Runtime.InteropServices;

namespace Helm.Platform.MacOS.Interop;

/// <summary>SystemConfiguration (<c>SCNetworkConfiguration.h</c>): user-facing interface names and types.</summary>
internal static partial class NativeMethods
{
    public const string SystemConfiguration =
        "/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration";

    /// <summary><c>CFArrayRef SCNetworkInterfaceCopyAll(void)</c>: create rule.</summary>
    [LibraryImport(SystemConfiguration, EntryPoint = "SCNetworkInterfaceCopyAll")]
    public static partial nint SCNetworkInterfaceCopyAll();

    /// <summary>
    /// <c>CFStringRef SCNetworkInterfaceGetBSDName(SCNetworkInterfaceRef)</c>: get rule, may be NULL.
    /// </summary>
    [LibraryImport(SystemConfiguration, EntryPoint = "SCNetworkInterfaceGetBSDName")]
    public static partial nint SCNetworkInterfaceGetBSDName(nint networkInterface);

    /// <summary><c>CFStringRef SCNetworkInterfaceGetInterfaceType(SCNetworkInterfaceRef)</c>: get rule.</summary>
    [LibraryImport(SystemConfiguration, EntryPoint = "SCNetworkInterfaceGetInterfaceType")]
    public static partial nint SCNetworkInterfaceGetInterfaceType(nint networkInterface);

    /// <summary>
    /// <c>CFStringRef SCNetworkInterfaceGetLocalizedDisplayName(SCNetworkInterfaceRef)</c>: get rule.
    /// </summary>
    [LibraryImport(SystemConfiguration, EntryPoint = "SCNetworkInterfaceGetLocalizedDisplayName")]
    public static partial nint SCNetworkInterfaceGetLocalizedDisplayName(nint networkInterface);
}
