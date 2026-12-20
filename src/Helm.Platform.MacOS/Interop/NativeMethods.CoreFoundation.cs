using System.Runtime.InteropServices;

namespace Helm.Platform.MacOS.Interop;

/// <summary>
/// CoreFoundation (CFBase.h, CFString.h, CFNumber.h, CFDictionary.h, CFArray.h). All CF objects are opaque
/// pointers; <c>CFIndex</c> is <c>signed long</c> (pointer sized), <c>CFTypeID</c> is <c>unsigned long</c>,
/// <c>Boolean</c> is <c>unsigned char</c>, <c>CFStringEncoding</c> is <c>UInt32</c>.
/// </summary>
internal static unsafe partial class NativeMethods
{
    public const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    /// <summary><c>kCFStringEncodingUTF8</c> (CFString.h).</summary>
    public const uint CFStringEncodingUtf8 = 0x08000100;

    /// <summary><c>kCFNumberSInt64Type</c> (CFNumber.h). <c>CFNumberType</c> is a <c>CFIndex</c> enum.</summary>
    public const nint CFNumberSInt64Type = 4;

    [LibraryImport(CoreFoundation, EntryPoint = "CFRelease")]
    public static partial void CFRelease(nint cf);

    [LibraryImport(CoreFoundation, EntryPoint = "CFGetTypeID")]
    public static partial nuint CFGetTypeID(nint cf);

    [LibraryImport(CoreFoundation, EntryPoint = "CFStringGetTypeID")]
    public static partial nuint CFStringGetTypeID();

    [LibraryImport(CoreFoundation, EntryPoint = "CFNumberGetTypeID")]
    public static partial nuint CFNumberGetTypeID();

    [LibraryImport(CoreFoundation, EntryPoint = "CFBooleanGetTypeID")]
    public static partial nuint CFBooleanGetTypeID();

    [LibraryImport(CoreFoundation, EntryPoint = "CFDictionaryGetTypeID")]
    public static partial nuint CFDictionaryGetTypeID();

    /// <summary><c>CFStringRef CFStringCreateWithCString(CFAllocatorRef, const char *, CFStringEncoding)</c>.</summary>
    [LibraryImport(CoreFoundation, EntryPoint = "CFStringCreateWithCString")]
    public static partial nint CFStringCreateWithCString(nint allocator, byte* cString, uint encoding);

    /// <summary><c>CFIndex CFStringGetLength(CFStringRef)</c>, in UTF-16 code units.</summary>
    [LibraryImport(CoreFoundation, EntryPoint = "CFStringGetLength")]
    public static partial nint CFStringGetLength(nint str);

    /// <summary>
    /// <c>Boolean CFStringGetCString(CFStringRef, char *buffer, CFIndex bufferSize, CFStringEncoding)</c>.
    /// </summary>
    [LibraryImport(CoreFoundation, EntryPoint = "CFStringGetCString")]
    public static partial byte CFStringGetCString(nint str, byte* buffer, nint bufferSize, uint encoding);

    /// <summary><c>Boolean CFNumberGetValue(CFNumberRef, CFNumberType, void *valuePtr)</c>.</summary>
    [LibraryImport(CoreFoundation, EntryPoint = "CFNumberGetValue")]
    public static partial byte CFNumberGetValue(nint number, nint type, void* value);

    [LibraryImport(CoreFoundation, EntryPoint = "CFBooleanGetValue")]
    public static partial byte CFBooleanGetValue(nint boolean);

    /// <summary>
    /// <c>const void *CFDictionaryGetValue(CFDictionaryRef, const void *key)</c>: get rule, not retained.
    /// </summary>
    [LibraryImport(CoreFoundation, EntryPoint = "CFDictionaryGetValue")]
    public static partial nint CFDictionaryGetValue(nint dictionary, nint key);

    [LibraryImport(CoreFoundation, EntryPoint = "CFArrayGetCount")]
    public static partial nint CFArrayGetCount(nint array);

    /// <summary><c>const void *CFArrayGetValueAtIndex(CFArrayRef, CFIndex)</c>: get rule, not retained.</summary>
    [LibraryImport(CoreFoundation, EntryPoint = "CFArrayGetValueAtIndex")]
    public static partial nint CFArrayGetValueAtIndex(nint array, nint index);
}
