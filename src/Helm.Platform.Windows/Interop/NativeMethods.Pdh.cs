using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Interop;

internal static partial class NativeMethods
{
    public const uint PdhStatusSuccess = 0;
    public const uint PdhMoreData = 0x800007D2;
    public const uint PdhNoData = 0x800007D5;
    public const uint PdhInvalidHandle = 0xC0000BBC;
    public const uint PdhCStatusValidData = 0;
    public const uint PdhCStatusNewData = 1;
    public const uint PdhFmtDouble = 0x00000200;
    public const uint PdhFmtNoCap100 = 0x00008000;

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint PdhOpenQuery(string? dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint PdhAddEnglishCounter(nint query, string fullCounterPath, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    public static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    public static partial uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type,
        out PdhFmtCounterValue value);

    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    public static unsafe partial uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize,
        out uint itemCount, void* itemBuffer);

    [LibraryImport("pdh.dll")]
    public static partial uint PdhCloseQuery(nint query);

    [StructLayout(LayoutKind.Explicit)]
    public struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct PdhFmtCounterValueItem
    {
        public char* Name;
        public PdhFmtCounterValue Value;
    }
}
