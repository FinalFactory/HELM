using System.Diagnostics;

namespace Helm.App.Diagnostics;

/// <summary>What <see cref="PerfCounters"/> counts: the per-sample UI work of the app.</summary>
internal enum PerfCounter
{
    /// <summary><see cref="Graphs.TimeGraph"/> render calls (time = whole Render, reloads included).</summary>
    TimeGraphRender,

    /// <summary><see cref="Graphs.TimeGraph"/> history reloads (time = reading history + building geometry).</summary>
    TimeGraphReload,

    SparklineRender,
    HeatStripRender,
    InlineBarRender,

    /// <summary>View-model updates run by <see cref="ViewModels.UiCoalescer"/> (one per session event, coalesced).</summary>
    ViewModelUpdate,

    /// <summary><see cref="ViewModels.ProcessTableViewModel"/> row rebuilds.</summary>
    ProcessTableRebuild,
}

/// <summary>
/// Counts and times the UI work of the app for the <c>HELM_PERF_LOG</c> diagnostic (<see cref="PerfLog"/>). Off by
/// default: then <see cref="Start"/> returns an inert scope and nothing is counted. UI thread only (the log thread
/// only reads); allocates nothing.
/// </summary>
internal static class PerfCounters
{
    private static readonly int Count = Enum.GetValues<PerfCounter>().Length;
    private static readonly long[] Calls = new long[Count];
    private static readonly long[] Ticks = new long[Count];
    private static readonly long[] Bytes = new long[Count];

    /// <summary>Set once by <see cref="PerfLog"/> before the window opens.</summary>
    public static bool Enabled { get; set; }

    /// <summary>Counts one call; dispose the scope to add its duration.</summary>
    public static Scope Start(PerfCounter counter)
    {
        if (!Enabled)
        {
            return default;
        }

        Calls[(int)counter]++;
        return new Scope((int)counter + 1, Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
    }

    /// <summary>Calls, total time (milliseconds) and bytes allocated so far.</summary>
    public static (long Calls, double Milliseconds, long Bytes) Read(PerfCounter counter) =>
        (Volatile.Read(ref Calls[(int)counter]),
            Stopwatch.GetElapsedTime(0, Volatile.Read(ref Ticks[(int)counter])).TotalMilliseconds,
            Volatile.Read(ref Bytes[(int)counter]));

    public readonly struct Scope(int counterPlusOne, long started, long allocated) : IDisposable
    {
        public void Dispose()
        {
            if (counterPlusOne > 0)
            {
                Ticks[counterPlusOne - 1] += Stopwatch.GetTimestamp() - started;
                Bytes[counterPlusOne - 1] += GC.GetAllocatedBytesForCurrentThread() - allocated;
            }
        }
    }
}
