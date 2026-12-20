namespace Helm.Platform.Linux.Tests.Sources;

/// <summary>Measures managed allocations of a warm, repeated read on the current thread.</summary>
internal static class Allocations
{
    public static long Measure(Action read, int iterations = 200)
    {
        // Warm up: first reads may grow buffers and JIT-compile.
        for (var i = 0; i < 3; i++)
        {
            read();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            read();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>
    /// Minimum bytes allocated by one call across <paramref name="attempts"/> warm calls. Use for live process/device
    /// scans where an unrelated OS process spawning mid-loop allocates its name once.
    /// </summary>
    public static long MeasureMinimum(Action read, int attempts = 10)
    {
        for (var i = 0; i < 3; i++)
        {
            read();
        }

        var minimum = long.MaxValue;
        for (var i = 0; i < attempts && minimum > 0; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            read();
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return minimum;
    }
}
