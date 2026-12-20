using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Platform.MacOS.Processes;

namespace Helm.Platform.MacOS.Tests.Processes;

/// <summary>Live checks against the running Mac. Skipped elsewhere; never run so far (no Mac available).</summary>
[SupportedOSPlatform("macos")]
public sealed class MacProcessLiveTests
{
    [MacOSFact]
    public void Current_process_is_listed_with_counters_and_details()
    {
        var source = new MacProcessSource();
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        var counters = processes.Single(p => p.ProcessId == Environment.ProcessId);
        Assert.True(counters.ParentProcessId > 0);
        Assert.True(counters.ThreadCount > 1);
        Assert.InRange(counters.WorkingSetBytes, 10UL << 20, 64UL << 30);
        Assert.True(counters.PrivateBytes > 0);
        Assert.True(counters.CpuTimeTicks > 0);
        using var self = Process.GetCurrentProcess();
        var started = new DateTime(counters.StartTimeTicks, DateTimeKind.Utc);
        Assert.InRange((self.StartTime.ToUniversalTime() - started).TotalSeconds, -0.01, 0.01);

        Assert.True(source.TryGetDetails(Environment.ProcessId, counters.StartTimeTicks, out var details));
        Assert.Equal(Environment.ProcessPath, details.ExecutablePath);
        Assert.Equal(Environment.UserName, details.UserName);
        Assert.Contains("testhost", details.CommandLine, StringComparison.OrdinalIgnoreCase);
        Assert.False(source.TryGetDetails(Environment.ProcessId, counters.StartTimeTicks + 1, out _));
    }

    [MacOSFact]
    public void Busy_thread_cpu_time_is_counted_and_warm_reads_do_not_allocate()
    {
        var source = new MacProcessSource();
        var processes = new List<ProcessCounters>(4096);
        Assert.True(source.Read(processes));
        var before = processes.Single(p => p.ProcessId == Environment.ProcessId).CpuTimeTicks;
        var watch = Stopwatch.StartNew();
        var x = 0UL;
        while (watch.ElapsedMilliseconds < 300)
        {
            x = (x * 6364136223846793005UL) + 1;
        }

        GC.KeepAlive(x);
        Assert.True(source.Read(processes));
        var spent = processes.Single(p => p.ProcessId == Environment.ProcessId).CpuTimeTicks - before;
        Assert.InRange(TimeSpan.FromTicks((long)spent).TotalMilliseconds, 250, 5000);

        for (var i = 0; i < 3; i++)
        {
            source.Read(processes);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 50; i++)
        {
            source.Read(processes);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocated);
    }

    [MacOSFact]
    public void Control_lowers_priority_and_terminates_a_child()
    {
        var source = new MacProcessSource();
        var control = new MacProcessControl();
        using var child = Process.Start("sleep", "60");
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var start = processes.Single(p => p.ProcessId == child.Id).StartTimeTicks;

        Assert.False(control.TryTerminate(child.Id, start + 1, out _));
        Assert.True(control.TrySetPriority(child.Id, start, ProcessPriority.BelowNormal, out var failure), failure);
        Assert.True(control.TryTerminate(child.Id, start, out failure), failure);
        Assert.True(child.WaitForExit(5000));
        Assert.False(control.TryTerminate(child.Id, start, out _));
    }
}
