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
}
