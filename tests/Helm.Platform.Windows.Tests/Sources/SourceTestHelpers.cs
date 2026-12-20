using System.Runtime.InteropServices;

namespace Helm.Platform.Windows.Tests.Sources;

/// <summary>Allocation measurement and a few Win32 calls that only the tests need.</summary>
internal static partial class SourceTestHelpers
{
    /// <summary>
    /// Bytes allocated on this thread by <paramref name="action"/> run <paramref name="iterations"/> times, after
    /// three warm-up runs (JIT, tiering, lazily grown buffers).
    /// </summary>
    public static long MeasureAllocations(Action action, int iterations = 50)
    {
        for (var i = 0; i < 3; i++)
        {
            action();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            action();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>Time since boot in 100 ns, excluding sleep and hibernation (CPU time does not advance then).</summary>
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetCurrentThread();

    /// <summary>User plus kernel CPU time of the calling thread (updated at the scheduler tick, ~15.6 ms).</summary>
    public static TimeSpan CurrentThreadCpuTime() =>
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)
            ? TimeSpan.FromTicks(kernel + user)
            : throw new InvalidOperationException("GetThreadTimes failed.");

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel,
        out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetThreadGroupAffinity(nint thread, in GroupAffinity affinity,
        out GroupAffinity previous);

    [StructLayout(LayoutKind.Sequential)]
    public struct GroupAffinity
    {
        public nuint Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }
}
