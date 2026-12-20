using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Sensors.Standard;
using Helm.Platform.Windows.Sources;
using Xunit.Abstractions;
using static Helm.Platform.Windows.Interop.NativeMethods;

namespace Helm.Platform.Windows.Tests.Sources;

[SupportedOSPlatform("windows")]
public class WindowsCpuSourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Info_describes_this_machine()
    {
        var source = WindowsCpuSource.Create();
        var info = source.Info;
        output.WriteLine($"{info.ModelName} | {info.Vendor} | {info.LogicalProcessorCount} logical | "
            + $"{info.PhysicalCoreCount} cores | {info.PackageCount} package(s) | groups {source.Groups.GroupCount}");

        Assert.False(string.IsNullOrWhiteSpace(info.ModelName));
        Assert.Equal(info.ModelName.Trim(), info.ModelName);
        Assert.False(string.IsNullOrWhiteSpace(info.Vendor));
        Assert.Equal(Environment.ProcessorCount, info.LogicalProcessorCount);
        Assert.InRange(info.PhysicalCoreCount, 1, info.LogicalProcessorCount);
        Assert.True(info.PackageCount >= 1);
    }

    [WindowsFact]
    public void Times_advance_and_utilization_is_a_percentage()
    {
        var source = WindowsCpuSource.Create();
        var count = source.Info.LogicalProcessorCount;
        var first = new CpuTimes[count];
        var second = new CpuTimes[count];

        // Bracket each read with timestamps: the true interval between the reads lies between the inner and the
        // outer distance, even if this thread is preempted around a read.
        var before1 = Stopwatch.GetTimestamp();
        Assert.True(source.TryReadTimes(first));
        var after1 = Stopwatch.GetTimestamp();
        Thread.Sleep(250);
        var before2 = Stopwatch.GetTimestamp();
        Assert.True(source.TryReadTimes(second));
        var after2 = Stopwatch.GetTimestamp();
        var shortest = Stopwatch.GetElapsedTime(after1, before2).Ticks;
        var longest = Stopwatch.GetElapsedTime(before1, after2).Ticks;

        CpuTimes total = default;
        var valid = 0;
        for (var i = 0; i < count; i++)
        {
            Assert.True(second[i].Total >= first[i].Total, $"processor {i} went backwards");
            if (CpuMath.TryDelta(first[i], second[i], out var delta))
            {
                Assert.InRange(CpuMath.Utilization(delta), 0, 100);
                CpuMath.Accumulate(ref total, delta);
                valid++;
            }
        }

        // Single processors can lag (a processor in tickless idle updates its idle time when it wakes up), but on
        // average every processor accounts the interval, give or take a few 15.6 ms clock ticks.
        var accounted = (double)total.Total / count;
        output.WriteLine($"{valid}/{count} processors with a delta; {accounted / 1e4:F1} ms accounted per processor "
            + $"over {shortest / 1e4:F1}..{longest / 1e4:F1} ms");
        Assert.True(valid >= count / 2);
        Assert.InRange(accounted, shortest - 500_000, longest + 500_000);

        var utilization = CpuMath.Utilization(total);
        output.WriteLine($"total utilization over 250 ms: {utilization:F1} %");
        Assert.InRange(utilization, 0, 100);
    }

    /// <summary>
    /// Empirical check of the field mapping: since boot, every processor's KernelTime + UserTime equals the time it
    /// was running (unbiased interrupt time, which excludes sleep). If KernelTime did not include DPC and interrupt
    /// time, adding them would be needed to reach it.
    /// </summary>
    [WindowsFact]
    public unsafe void KernelTime_includes_idle_dpc_and_interrupt_time()
    {
        var groups = ProcessorGroups.Query();
        var buffer = new SystemProcessorPerformanceInfo[groups.MaxGroupSize];
        ulong now;
        uint returned;
        fixed (SystemProcessorPerformanceInfo* pointer = buffer)
        {
            ushort group = 0;
            Assert.True(NtQuerySystemInformationEx(SysInfoClassProcessorPerformance, &group, sizeof(ushort), pointer,
                (uint)(buffer.Length * sizeof(SystemProcessorPerformanceInfo)), &returned) >= 0);
            Assert.True(SourceTestHelpers.QueryUnbiasedInterruptTime(out now));
        }

        var count = (int)(returned / (uint)sizeof(SystemProcessorPerformanceInfo));
        Assert.Equal(groups.GetCount(0), count);
        double sumWithout = 0, sumWith = 0, sumDpcInterrupt = 0;
        for (var i = 0; i < count; i++)
        {
            var raw = buffer[i];
            var kernelUser = raw.KernelTime + raw.UserTime;
            var dpcInterrupt = raw.DpcTime + raw.InterruptTime;
            sumWithout += Math.Abs((double)kernelUser - now);
            sumWith += Math.Abs((double)(kernelUser + dpcInterrupt) - now);
            sumDpcInterrupt += dpcInterrupt;
            Assert.True(raw.KernelTime >= raw.IdleTime, $"processor {i}: kernel < idle");
            if (i < 4)
            {
                output.WriteLine($"cpu {i}: K+U-now {(kernelUser - (long)now) / 1e7:F3} s, DPC+INT "
                    + $"{dpcInterrupt / 1e7:F3} s, idle {raw.IdleTime / 1e7:F1} s, now {now / 1e7:F1} s");
            }
        }

        output.WriteLine($"mean |K+U-now| {sumWithout / count / 1e7:F3} s; mean |K+U+D+I-now| "
            + $"{sumWith / count / 1e7:F3} s; mean D+I {sumDpcInterrupt / count / 1e7:F3} s");
        // Only meaningful once DPC and interrupt time is clearly above the accounting noise (a few clock ticks).
        if (sumDpcInterrupt / count < 2e7)
        {
            // Right after boot there is too little DPC and interrupt time to tell the two hypotheses apart.
            output.WriteLine("inconclusive: less than 2 s of DPC and interrupt time per processor since boot");
            return;
        }

        Assert.True(sumWithout < sumWith, "KernelTime appears to exclude DPC and interrupt time");
        // Observed on physical hardware: K+U is close to the time since boot, while DPC+INT is much larger after
        // hours of uptime. On freshly booted VMs, hypervisor time steal can widen the offset relative to a small D+I,
        // so only check the tight ratio once uptime is substantial (> 10 min).
        if (now > 600UL * 10_000_000)
        {
            Assert.True(sumWithout < sumDpcInterrupt / 10, "KernelTime + UserTime is far from the time since boot");
        }
    }

    /// <summary>
    /// Ordering check: a thread pinned to logical processor k makes processor k (and not another) busy, so the
    /// flat index matches the OS numbering.
    /// </summary>
    [WindowsFact]
    public void Flat_index_matches_os_processor_numbering()
    {
        var source = WindowsCpuSource.Create();
        var groups = source.Groups;
        var last = groups.LogicalProcessorCount - 1;
        foreach (var logical in new[] { 1, last })
        {
            var group = 0;
            while (logical >= groups.GetOffset(group) + groups.GetCount(group))
            {
                group++;
            }

            var number = logical - groups.GetOffset(group);
            var before = new CpuTimes[groups.LogicalProcessorCount];
            var after = new CpuTimes[groups.LogicalProcessorCount];
            Assert.True(source.TryReadTimes(before));
            SpinOn((ushort)group, number, TimeSpan.FromMilliseconds(400));
            Assert.True(source.TryReadTimes(after));

            Assert.True(CpuMath.TryDelta(before[logical], after[logical], out var delta));
            var utilization = CpuMath.Utilization(delta);
            output.WriteLine($"pinned to {group}:{number} -> logical {logical} utilization {utilization:F1} %");
            Assert.True(utilization > 80, $"logical {logical} was only {utilization:F1} % busy");
        }
    }

    [WindowsFact]
    public void Warm_TryReadTimes_allocates_nothing()
    {
        var source = WindowsCpuSource.Create();
        var times = new CpuTimes[source.Info.LogicalProcessorCount];
        var allocated = SourceTestHelpers.MeasureAllocations(() => source.TryReadTimes(times), 200);
        Assert.Equal(0, allocated);
    }

    [WindowsFact]
    public void Map_splits_kernel_time_and_never_underflows()
    {
        var mapped = WindowsCpuSource.Map(new SystemProcessorPerformanceInfo
        {
            IdleTime = 600, KernelTime = 1000, UserTime = 300, DpcTime = 50, InterruptTime = 25,
        });
        Assert.Equal(300UL, mapped.User);
        Assert.Equal(325UL, mapped.System);
        Assert.Equal(600UL, mapped.Idle);
        Assert.Equal(25UL, mapped.Irq);
        Assert.Equal(50UL, mapped.SoftIrq);
        Assert.Equal(1300UL, mapped.Total);

        var skewed = WindowsCpuSource.Map(new SystemProcessorPerformanceInfo
        {
            IdleTime = 1000, KernelTime = 990, UserTime = 10, DpcTime = 5, InterruptTime = 5,
        });
        Assert.Equal(0UL, skewed.System);
    }

    [WindowsFact]
    public void ParseTopology_maps_packages_across_processor_groups()
    {
        Assert.Equal(8, nint.Size);
        // Two groups of 64 processors; package 0 = group 0, package 1 = group 1; 64 cores with 2 threads each.
        var groups = new ProcessorGroups([64, 64]);
        var buffer = new List<byte>();
        for (var core = 0; core < 64; core++)
        {
            var group = (ushort)(core / 32);
            var mask = 3UL << (core % 32 * 2);
            buffer.AddRange(Entry(RelationProcessorCore, (mask, group)));
        }

        buffer.AddRange(Entry(RelationProcessorPackage, (ulong.MaxValue, 0)));
        buffer.AddRange(Entry(2 /* RelationCache: ignored */, (ulong.MaxValue, 0)));
        buffer.AddRange(Entry(RelationProcessorPackage, (ulong.MaxValue, 1)));

        var (cores, packages) = WindowsCpuSource.ParseTopology(buffer.ToArray(), groups);

        Assert.Equal(64, cores);
        Assert.NotNull(packages);
        Assert.Equal(128, packages.Length);
        Assert.All(packages.Take(64), static p => Assert.Equal(0, p));
        Assert.All(packages.Skip(64), static p => Assert.Equal(1, p));
    }

    [WindowsFact]
    public void ParseTopology_returns_no_package_map_for_one_package()
    {
        var groups = new ProcessorGroups([4]);
        var buffer = Entry(RelationProcessorCore, (3UL, 0)).Concat(Entry(RelationProcessorCore, (12UL, 0)))
            .Concat(Entry(RelationProcessorPackage, (15UL, 0))).ToArray();

        var (cores, packages) = WindowsCpuSource.ParseTopology(buffer, groups);

        Assert.Equal(2, cores);
        Assert.Null(packages);
    }

    /// <summary>One SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX record with one GROUP_AFFINITY (64-bit layout).</summary>
    private static byte[] Entry(int relationship, (ulong Mask, ushort Group) affinity)
    {
        var entry = new byte[48];
        BitConverter.TryWriteBytes(entry.AsSpan(0), relationship);
        BitConverter.TryWriteBytes(entry.AsSpan(4), entry.Length);
        BitConverter.TryWriteBytes(entry.AsSpan(30), (ushort)1);
        BitConverter.TryWriteBytes(entry.AsSpan(32), affinity.Mask);
        BitConverter.TryWriteBytes(entry.AsSpan(40), affinity.Group);
        return entry;
    }

    private static void SpinOn(ushort group, int number, TimeSpan duration)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var affinity = new SourceTestHelpers.GroupAffinity { Mask = (nuint)1 << number, Group = group };
            if (!SourceTestHelpers.SetThreadGroupAffinity(SourceTestHelpers.GetCurrentThread(), affinity, out _))
            {
                failure = new InvalidOperationException("SetThreadGroupAffinity failed.");
                return;
            }

            var end = Environment.TickCount64 + (long)duration.TotalMilliseconds;
            var x = 0UL;
            while (Environment.TickCount64 < end)
            {
                x = (x * 6364136223846793005UL) + 1442695040888963407UL;
            }

            GC.KeepAlive(x);
        });
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}
