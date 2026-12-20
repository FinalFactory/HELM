using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsMemorySourceTests(ITestOutputHelper output)
{
    private const ulong GiB = 1UL << 30;

    [WindowsFact]
    public void Reading_is_plausible()
    {
        var source = WindowsMemorySource.Create();
        Assert.True(source.TryRead(out var r));
        output.WriteLine($"total {r.Total / (double)GiB:F2} GiB, available {r.Available / (double)GiB:F2}, cached "
            + $"{r.Cached / (double)GiB:F2}, commit {r.CommitTotal / (double)GiB:F2}/{r.CommitLimit / (double)GiB:F2}, "
            + $"swap {r.SwapUsed / (double)GiB:F2}/{r.SwapTotal / (double)GiB:F2} GiB");

        Assert.True(r.Total >= GiB);
        Assert.InRange(r.Available, 1UL, r.Total);
        Assert.Equal(0UL, r.Used); // the core derives it
        Assert.InRange(r.Cached, 0UL, r.Total);
        Assert.InRange(r.CommitTotal, 1UL, r.CommitLimit);
        Assert.InRange(r.SwapUsed, 0UL, r.SwapTotal);
        // The commit limit is RAM (minus what the kernel keeps) plus the page files.
        Assert.InRange(r.CommitLimit, r.Total / 2, r.Total + r.SwapTotal);

        // The managed runtime sees the same physical memory.
        var gcTotal = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        Assert.Equal(r.Total, gcTotal);
    }

    [WindowsFact]
    public void Warm_TryRead_allocates_nothing()
    {
        var source = WindowsMemorySource.Create();
        var allocated = SourceTestHelpers.MeasureAllocations(() => source.TryRead(out _), 100);
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public unsafe void Values_match_GetPerformanceInfo()
    {
        // The cheap NtQuerySystemInformation figures replace GetPerformanceInfo, which walks every process.
        var source = WindowsMemorySource.Create();
        var bestCommitDelta = ulong.MaxValue;
        var bestCacheDelta = ulong.MaxValue;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var performance = new PerformanceInformation { Size = (uint)sizeof(PerformanceInformation) };
            Assert.True(source.TryRead(out var reading));
            Assert.True(K32GetPerformanceInfo(ref performance, performance.Size));
            var pageSize = (ulong)performance.PageSize;
            Assert.Equal((ulong)Environment.SystemPageSize, pageSize);
            Assert.Equal((ulong)performance.CommitLimit * pageSize, reading.CommitLimit);
            bestCommitDelta = Math.Min(bestCommitDelta, Delta((ulong)performance.CommitTotal * pageSize, reading.CommitTotal));
            bestCacheDelta = Math.Min(bestCacheDelta, Delta((ulong)performance.SystemCache * pageSize, reading.Cached));
            output.WriteLine($"commit {reading.CommitTotal} vs {(ulong)performance.CommitTotal * pageSize}, cache "
                + $"{reading.Cached} vs {(ulong)performance.SystemCache * pageSize}");
        }

        // The two calls are microseconds apart; commit and cache move by a few pages in between.
        Assert.InRange(bestCommitDelta, 0UL, 16UL << 20);
        Assert.InRange(bestCacheDelta, 0UL, 16UL << 20);

        static ulong Delta(ulong a, ulong b) => a > b ? a - b : b - a;
    }

    [WindowsFact]
    public void Read_cost_is_reported()
    {
        // Spaced like real ticks: a tight loop keeps kernel data in cache and hides the cost of a process walk.
        var source = WindowsMemorySource.Create();
        source.TryRead(out _);
        const int reads = 20;
        var total = TimeSpan.Zero;
        for (var i = 0; i < reads; i++)
        {
            Thread.Sleep(50);
            var start = Stopwatch.GetTimestamp();
            source.TryRead(out _);
            total += Stopwatch.GetElapsedTime(start);
        }

        var perRead = total.TotalMilliseconds / reads;
        output.WriteLine($"TryRead: {perRead:F3} ms per read (50 ms apart)");
        Assert.True(perRead < 20);
    }
}
