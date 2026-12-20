using System.Runtime.Versioning;
using System.Text;

namespace Helm.Platform.MacOS.Interop;

/// <summary>An owned, immutable <c>CFStringRef</c> used as a dictionary or registry key. Create once, reuse.</summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe class CFKey : IDisposable
{
    private nint _handle;

    public CFKey(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* pointer = bytes)
        {
            _handle = NativeMethods.CFStringCreateWithCString(0, pointer, NativeMethods.CFStringEncodingUtf8);
        }

        if (_handle == 0)
        {
            throw new InvalidOperationException($"CFStringCreateWithCString failed for '{text}'.");
        }

        Text = text;
    }

    public string Text { get; }

    public nint Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle == 0, this);
            return _handle;
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            NativeMethods.CFRelease(_handle);
            _handle = 0;
        }
    }
}

/// <summary>Typed, allocation-free access to CF values. Every read checks the CF type first.</summary>
[SupportedOSPlatform("macos")]
internal static unsafe class CF
{
    private static readonly Lazy<TypeIds> Types = new(static () => new TypeIds(
        NativeMethods.CFStringGetTypeID(), NativeMethods.CFNumberGetTypeID(), NativeMethods.CFBooleanGetTypeID(),
        NativeMethods.CFDictionaryGetTypeID()));

    public static bool IsDictionary(nint value) =>
        value != 0 && NativeMethods.CFGetTypeID(value) == Types.Value.Dictionary;

    /// <summary>Reads a CFNumber as SInt64. CF converts other integer widths losslessly.</summary>
    public static bool TryGetInt64(nint number, out long value)
    {
        long result = 0;
        if (number != 0 && NativeMethods.CFGetTypeID(number) == Types.Value.Number &&
            NativeMethods.CFNumberGetValue(number, NativeMethods.CFNumberSInt64Type, &result) != 0)
        {
            value = result;
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryGetBoolean(nint boolean, out bool value)
    {
        if (boolean != 0 && NativeMethods.CFGetTypeID(boolean) == Types.Value.Boolean)
        {
            value = NativeMethods.CFBooleanGetValue(boolean) != 0;
            return true;
        }

        value = false;
        return false;
    }

    /// <summary>
    /// Copies a CFString as UTF-8 into <paramref name="destination"/> without a NUL. -1 if it does not fit.
    /// </summary>
    public static int CopyUtf8(nint str, Span<byte> destination)
    {
        if (str == 0 || NativeMethods.CFGetTypeID(str) != Types.Value.String || destination.Length < 2)
        {
            return -1;
        }

        fixed (byte* buffer = destination)
        {
            if (NativeMethods.CFStringGetCString(str, buffer, destination.Length,
                    NativeMethods.CFStringEncodingUtf8) == 0)
            {
                return -1;
            }
        }

        var end = destination.IndexOf((byte)0);
        return end < 0 ? -1 : end;
    }

    /// <summary>Converts a CFString to a managed string. Allocates: discovery only.</summary>
    public static string? ToManagedString(nint str)
    {
        if (str == 0 || NativeMethods.CFGetTypeID(str) != Types.Value.String)
        {
            return null;
        }

        // UTF-8 needs at most 3 bytes per UTF-16 unit (surrogate pairs: 4 bytes for 2 units), plus the NUL.
        var length = (int)Math.Min(NativeMethods.CFStringGetLength(str), 16_384);
        var buffer = new byte[length * 3 + 1];
        var written = CopyUtf8(str, buffer);
        if (written < 0)
        {
            return null;
        }

        var text = DarwinDecoding.DecodeCString(buffer.AsSpan(0, written));
        return text.Length == 0 ? null : text;
    }

    private sealed record TypeIds(nuint String, nuint Number, nuint Boolean, nuint Dictionary);
}

/// <summary>Reads typed registry properties of an IOKit object. Each call is one Mach IPC round trip.</summary>
[SupportedOSPlatform("macos")]
internal static unsafe class IORegistry
{
    public static bool TryGetInt64(uint entry, CFKey key, out long value)
    {
        var property = NativeMethods.IORegistryEntryCreateCFProperty(entry, key.Handle, 0, 0);
        if (property == 0)
        {
            value = 0;
            return false;
        }

        try
        {
            return CF.TryGetInt64(property, out value);
        }
        finally
        {
            NativeMethods.CFRelease(property);
        }
    }

    public static bool TryGetBoolean(uint entry, CFKey key, out bool value)
    {
        var property = NativeMethods.IORegistryEntryCreateCFProperty(entry, key.Handle, 0, 0);
        if (property == 0)
        {
            value = false;
            return false;
        }

        try
        {
            return CF.TryGetBoolean(property, out value);
        }
        finally
        {
            NativeMethods.CFRelease(property);
        }
    }

    /// <summary>Reads a string property into a buffer without allocating. Returns the byte count, or -1.</summary>
    public static int CopyUtf8(uint entry, CFKey key, Span<byte> destination)
    {
        var property = NativeMethods.IORegistryEntryCreateCFProperty(entry, key.Handle, 0, 0);
        if (property == 0)
        {
            return -1;
        }

        try
        {
            return CF.CopyUtf8(property, destination);
        }
        finally
        {
            NativeMethods.CFRelease(property);
        }
    }

    /// <summary>Reads a string property. Allocates: discovery only.</summary>
    public static string? GetString(uint entry, CFKey key)
    {
        var property = NativeMethods.IORegistryEntryCreateCFProperty(entry, key.Handle, 0, 0);
        if (property == 0)
        {
            return null;
        }

        try
        {
            return CF.ToManagedString(property);
        }
        finally
        {
            NativeMethods.CFRelease(property);
        }
    }

    /// <summary>
    /// Looks up <paramref name="key"/> on the entry or its parents in the service plane, and returns the string
    /// <paramref name="innerKey"/> of that dictionary. Allocates: discovery only.
    /// </summary>
    public static string? SearchParentsDictionaryString(uint entry, CFKey key, CFKey innerKey)
    {
        nint dictionary;
        fixed (byte* plane = "IOService\0"u8)
        {
            dictionary = NativeMethods.IORegistryEntrySearchCFProperty(entry, plane, key.Handle, 0,
                NativeMethods.IORegistryIterateRecursively | NativeMethods.IORegistryIterateParents);
        }

        if (dictionary == 0)
        {
            return null;
        }

        try
        {
            return CF.IsDictionary(dictionary)
                ? CF.ToManagedString(NativeMethods.CFDictionaryGetValue(dictionary, innerKey.Handle))
                : null;
        }
        finally
        {
            NativeMethods.CFRelease(dictionary);
        }
    }

    public static bool ConformsTo(uint entry, ReadOnlySpan<byte> classNameZ)
    {
        fixed (byte* name = classNameZ)
        {
            return NativeMethods.IOObjectConformsTo(entry, name) != 0;
        }
    }

    /// <summary>First child in the service plane, or 0. The caller releases it.</summary>
    public static uint GetChild(uint entry)
    {
        uint child = 0;
        fixed (byte* plane = "IOService\0"u8)
        {
            return NativeMethods.IORegistryEntryGetChildEntry(entry, plane, &child) == NativeMethods.KernSuccess
                ? child
                : 0;
        }
    }

    /// <summary>First parent in the service plane, or 0. The caller releases it.</summary>
    public static uint GetParent(uint entry)
    {
        uint parent = 0;
        fixed (byte* plane = "IOService\0"u8)
        {
            return NativeMethods.IORegistryEntryGetParentEntry(entry, plane, &parent) == NativeMethods.KernSuccess
                ? parent
                : 0;
        }
    }

    /// <summary>
    /// Drops one reference to an IOKit object. The kern_return_t is ignored on purpose: a failed release means the
    /// handle was already invalid, and there is nothing left to clean up.
    /// </summary>
    public static void Release(uint obj) => _ = NativeMethods.IOObjectRelease(obj);

    /// <summary>
    /// Matching dictionary for a class name (<c>IOServiceMatching</c>); consumed by the lookup calls.
    /// </summary>
    public static nint Matching(ReadOnlySpan<byte> classNameZ)
    {
        fixed (byte* name = classNameZ)
        {
            return NativeMethods.IOServiceMatching(name);
        }
    }
}
