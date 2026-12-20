using System.Runtime.InteropServices;

namespace Helm.Platform.MacOS.Interop;

/// <summary>
/// IOKit (IOKitUser <c>IOKitLib.h</c>). <c>io_object_t</c>, <c>io_iterator_t</c>, <c>io_service_t</c> and
/// <c>io_registry_entry_t</c> are <c>mach_port_t</c> (32-bit); <c>io_name_t</c> parameters are C strings;
/// <c>boolean_t</c> is a 32-bit int; <c>IOOptionBits</c> is <c>UInt32</c>.
/// </summary>
internal static unsafe partial class NativeMethods
{
    public const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";

    /// <summary><c>kIOMainPortDefault</c> is defined as <c>MACH_PORT_NULL</c>: "use the default".</summary>
    public const uint IOMainPortDefault = 0;

    /// <summary><c>kIORegistryIterateRecursively</c> (IOKitLib.h).</summary>
    public const uint IORegistryIterateRecursively = 1;

    /// <summary><c>kIORegistryIterateParents</c> (IOKitLib.h).</summary>
    public const uint IORegistryIterateParents = 2;

    /// <summary>
    /// <c>CFMutableDictionaryRef IOServiceMatching(const char *name)</c>. The result is consumed by
    /// <see cref="IOServiceGetMatchingServices"/> / <see cref="IOServiceGetMatchingService"/>.
    /// </summary>
    [LibraryImport(IOKit, EntryPoint = "IOServiceMatching")]
    public static partial nint IOServiceMatching(byte* name);

    /// <summary>Consumes one reference of <paramref name="matching"/>, also on failure.</summary>
    [LibraryImport(IOKit, EntryPoint = "IOServiceGetMatchingServices")]
    public static partial int IOServiceGetMatchingServices(uint mainPort, nint matching, uint* iterator);

    /// <summary>Consumes one reference of <paramref name="matching"/>. Returns 0 when nothing matched.</summary>
    [LibraryImport(IOKit, EntryPoint = "IOServiceGetMatchingService")]
    public static partial uint IOServiceGetMatchingService(uint mainPort, nint matching);

    [LibraryImport(IOKit, EntryPoint = "IOIteratorNext")]
    public static partial uint IOIteratorNext(uint iterator);

    [LibraryImport(IOKit, EntryPoint = "IOObjectRelease")]
    public static partial int IOObjectRelease(uint obj);

    [LibraryImport(IOKit, EntryPoint = "IOObjectConformsTo")]
    public static partial int IOObjectConformsTo(uint obj, byte* className);

    /// <summary><c>boolean_t IOObjectIsEqualTo(io_object_t, io_object_t)</c>: same kernel object.</summary>
    [LibraryImport(IOKit, EntryPoint = "IOObjectIsEqualTo")]
    public static partial int IOObjectIsEqualTo(uint first, uint second);

    [LibraryImport(IOKit, EntryPoint = "IORegistryEntryGetChildEntry")]
    public static partial int IORegistryEntryGetChildEntry(uint entry, byte* plane, uint* child);

    [LibraryImport(IOKit, EntryPoint = "IORegistryEntryGetParentEntry")]
    public static partial int IORegistryEntryGetParentEntry(uint entry, byte* plane, uint* parent);

    /// <summary>
    /// Create rule: the caller releases the result with <see cref="CFRelease"/>. Returns 0 if absent.
    /// </summary>
    [LibraryImport(IOKit, EntryPoint = "IORegistryEntryCreateCFProperty")]
    public static partial nint IORegistryEntryCreateCFProperty(uint entry, nint key, nint allocator, uint options);

    /// <summary>Create rule; searches parents or children depending on <paramref name="options"/>.</summary>
    [LibraryImport(IOKit, EntryPoint = "IORegistryEntrySearchCFProperty")]
    public static partial nint IORegistryEntrySearchCFProperty(uint entry, byte* plane, nint key, nint allocator,
        uint options);
}
