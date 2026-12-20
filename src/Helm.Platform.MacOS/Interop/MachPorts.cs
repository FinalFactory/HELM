using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Helm.Platform.MacOS.Interop;

/// <summary>
/// The process's Mach task and host ports, resolved once.
/// </summary>
/// <remarks>
/// <para>
/// <c>mach_task_self()</c> is a macro over the global <c>mach_task_self_</c> (libsyscall <c>mach/mach_init.h</c>),
/// which libSystem fills at startup from <c>task_self_trap()</c>. There is no function to bind to, so the global is
/// read once through <see cref="NativeLibrary.GetExport"/> (dlsym follows libSystem's re-export of
/// libsystem_kernel). Calling <c>task_self_trap</c> instead would add a user reference to the task port on every
/// call, which we would then have to drop again.
/// </para>
/// <para>
/// <c>mach_host_self()</c> adds a send right on every call, so it is called once and the right is kept for the
/// process lifetime (one right; the kernel drops it at exit).
/// </para>
/// </remarks>
[SupportedOSPlatform("macos")]
internal static class MachPorts
{
    private static readonly Lazy<(uint Task, uint Host)> Ports = new(Resolve);

    /// <summary><c>mach_task_self()</c>.</summary>
    public static uint Task => Ports.Value.Task;

    /// <summary><c>mach_host_self()</c>, cached.</summary>
    public static uint Host => Ports.Value.Host;

    private static unsafe (uint Task, uint Host) Resolve()
    {
        var library = NativeLibrary.Load(NativeMethods.LibSystem);
        uint task;
        try
        {
            task = *(uint*)NativeLibrary.GetExport(library, "mach_task_self_");
        }
        finally
        {
            // Only drops our dlopen reference; libSystem itself is never unloaded.
            NativeLibrary.Free(library);
        }

        if (task == 0)
        {
            throw new InvalidOperationException("mach_task_self_ is not initialized.");
        }

        var host = NativeMethods.MachHostSelf();
        if (host == 0)
        {
            throw new InvalidOperationException("mach_host_self() returned MACH_PORT_NULL.");
        }

        return (task, host);
    }
}
