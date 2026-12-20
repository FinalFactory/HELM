using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Platform;
using Helm.Core.Processes;
using Helm.Platform.Linux.Processes;
using Helm.Platform.Linux.Tests.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Linux.Tests.Processes;

/// <summary>Reads and controls real processes of the machine (or container) the tests run on.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxProcessLiveTests(ITestOutputHelper output)
{
    private static readonly LinuxPlatformOptions Live = new();

    [LinuxFact]
    public void Current_process_is_listed_with_plausible_counters_and_details()
    {
        using var source = CreateLive();
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        Assert.True(source.IsNative);
        Assert.True(processes.Count > 1);
        Assert.Equal(processes.Count, processes.Select(p => p.ProcessId).Distinct().Count());
        using var self = Process.GetCurrentProcess();
        var counters = processes.Single(p => p.ProcessId == Environment.ProcessId);
        Assert.True(counters.ParentProcessId > 0);
        Assert.True(counters.ThreadCount > 1);
        Assert.InRange(counters.WorkingSetBytes, 10UL << 20, 64UL << 30);
        Assert.InRange(counters.PrivateBytes, 1UL << 20, counters.WorkingSetBytes);
        Assert.True(counters.CpuTimeTicks > 0);
        // btime has whole seconds, so the start time may be up to a second early.
        var started = new DateTime(counters.StartTimeTicks, DateTimeKind.Utc);
        Assert.InRange((self.StartTime.ToUniversalTime() - started).TotalSeconds, -0.05, 1.05);

        Assert.True(source.TryGetDetails(Environment.ProcessId, counters.StartTimeTicks, out var details));
        output.WriteLine($"{details.Name} | {details.ExecutablePath} | {details.UserName} | {details.CommandLine}");
        Assert.Equal(self.ProcessName, details.Name);
        Assert.Equal(Environment.ProcessPath, details.ExecutablePath);
        Assert.Equal(Environment.UserName, details.UserName);
        Assert.NotNull(details.CommandLine);
        Assert.Contains("testhost", details.CommandLine, StringComparison.OrdinalIgnoreCase);
    }

    [LinuxFact]
    public void Cpu_time_of_a_busy_thread_is_counted()
    {
        using var source = CreateLive();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var before = processes.Single(p => p.ProcessId == Environment.ProcessId).CpuTimeTicks;

        var cpuStart = Environment.CpuUsage.TotalTime;
        var busy = new Thread(() =>
        {
            var watch = Stopwatch.StartNew();
            var x = 0UL;
            while (Environment.CpuUsage.TotalTime - cpuStart < TimeSpan.FromMilliseconds(350) &&
                   watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                for (var i = 0; i < 10_000; i++)
                {
                    x = (x * 6364136223846793005UL) + 1;
                }
            }

            GC.KeepAlive(x);
        });
        busy.Start();
        busy.Join();

        Assert.True(source.Read(processes));
        var spent = TimeSpan.FromTicks((long)(processes.Single(p => p.ProcessId == Environment.ProcessId)
            .CpuTimeTicks - before));
        output.WriteLine($"CPU time over busy loop: {spent.TotalMilliseconds} ms");
        Assert.InRange(spent.TotalMilliseconds, 200, 5000);
    }

    [LinuxFact]
    public void Warm_read_allocates_nothing()
    {
        using var source = CreateLive();
        var processes = new List<ProcessCounters>(4096);

        var allocated = Allocations.Measure(() => source.Read(processes));

        Assert.Equal(0, allocated);
        Assert.True(processes.Count > 1);
    }

    [LinuxFact]
    public void Cost_per_tick_with_many_processes()
    {
        var children = new List<Process>();
        try
        {
            for (var i = 0; i < 300; i++)
            {
                children.Add(Process.Start("sleep", "60"));
            }

            using var source = CreateLive();
            var processes = new List<ProcessCounters>(4096);
            Assert.True(source.Read(processes));
            const int Iterations = 50;
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Iterations; i++)
            {
                source.Read(processes);
            }

            var perTick = watch.Elapsed.TotalMilliseconds / Iterations;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{processes.Count} processes: {perTick:F3} ms per Read, " +
                $"{perTick * 1000 / processes.Count:F2} µs per process, {source.OpenHandleCount} descriptors open"));
            Assert.True(processes.Count >= 300);
            Assert.Equal(0, Allocations.Measure(() => source.Read(processes), iterations: 20));
        }
        finally
        {
            foreach (var child in children)
            {
                child.Kill();
                child.WaitForExit();
                child.Dispose();
            }
        }
    }

    [LinuxFact]
    public void Platform_registers_processes_and_control()
    {
        using var services = PlatformBuilder.Build(new LinuxPlatform());

        Assert.True(services.Has<IProcessSource>());
        Assert.True(services.Has<IProcessControl>());
        Assert.DoesNotContain(services.Diagnostics, d => d.StartsWith("Process", StringComparison.Ordinal));
    }

    [LinuxFact]
    public void Control_lowers_priority_and_terminates_a_child_but_not_a_reused_pid()
    {
        using var source = CreateLive();
        var control = new LinuxProcessControl(Live, source.Clock);
        using var child = Process.Start("sleep", "60");
        var start = StartTimeOf(source, child.Id);

        Assert.False(control.TrySetPriority(child.Id, start + 1, ProcessPriority.Idle, out var reused));
        Assert.Equal(LinuxProcessControl.ExitedMessage, reused);
        Assert.False(control.TryTerminate(child.Id, start - TimeSpan.TicksPerSecond, out _));
        Assert.Equal(0, NiceOf(child.Id));
        Assert.False(child.HasExited);

        Assert.True(control.TrySetPriority(child.Id, start, ProcessPriority.BelowNormal, out var failure), failure);
        Assert.Equal(10, NiceOf(child.Id));
        Assert.True(control.TrySetPriority(child.Id, start, ProcessPriority.Idle, out failure), failure);
        Assert.Equal(19, NiceOf(child.Id));

        Assert.True(control.TryTerminate(child.Id, start, out failure), failure);
        Assert.True(child.WaitForExit(5000));
        Assert.Equal(128 + 15, child.ExitCode); // Ended by SIGTERM.

        Assert.False(control.TryTerminate(child.Id, start, out failure));
        Assert.Equal(LinuxProcessControl.ExitedMessage, failure);
    }

    [LinuxFact]
    public void Priority_is_applied_to_every_thread()
    {
        if (!HasCapability(CapSysNice))
        {
            // Restoring Normal afterwards needs CAP_SYS_NICE (Docker drops it even for root; run the container with
            // --cap-add=SYS_NICE to cover this test); without it the test host would stay lowered.
            output.WriteLine("Skipped: needs CAP_SYS_NICE to restore the priority.");
            return;
        }

        using var source = CreateLive();
        var control = new LinuxProcessControl(Live, source.Clock);
        var start = StartTimeOf(source, Environment.ProcessId);
        try
        {
            Assert.True(control.TrySetPriority(Environment.ProcessId, start, ProcessPriority.BelowNormal,
                out var failure), failure);
            var threads = Directory.GetDirectories($"/proc/{Environment.ProcessId}/task");
            Assert.True(threads.Length > 1);
            Assert.All(threads, t => Assert.Equal(10, NiceOfFile(Path.Combine(t, "stat"))));
        }
        finally
        {
            Assert.True(control.TrySetPriority(Environment.ProcessId, start, ProcessPriority.Normal, out var failure),
                failure);
        }
    }

    [LinuxFact]
    public void Raising_priority_needs_cap_sys_nice()
    {
        using var source = CreateLive();
        var control = new LinuxProcessControl(Live, source.Clock);
        using var child = Process.Start("sleep", "60");
        try
        {
            var start = StartTimeOf(source, child.Id);
            Assert.True(control.TrySetPriority(child.Id, start, ProcessPriority.BelowNormal, out var failure), failure);

            var raised = control.TrySetPriority(child.Id, start, ProcessPriority.High, out failure);

            output.WriteLine($"CAP_SYS_NICE: {HasCapability(CapSysNice)}; raise: {raised} {failure}");
            if (HasCapability(CapSysNice))
            {
                Assert.True(raised, failure);
                Assert.Equal(-10, NiceOf(child.Id));
            }
            else
            {
                Assert.False(raised);
                Assert.Contains("CAP_SYS_NICE", failure, StringComparison.Ordinal);
                Assert.Equal(10, NiceOf(child.Id));
            }
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
        }
    }

    [LinuxFact]
    public void Control_rejects_ids_that_would_signal_groups()
    {
        using var source = CreateLive();
        var control = new LinuxProcessControl(Live, source.Clock);

        Assert.False(control.TryTerminate(0, 0, out var failure));
        Assert.NotNull(failure);
        Assert.False(control.TryTerminate(-1, 0, out _));
        Assert.False(control.TrySetPriority(0, 0, ProcessPriority.Idle, out _));
        Assert.False(control.TrySetPriority(Environment.ProcessId, 0, (ProcessPriority)42, out failure));
        Assert.Equal("Unknown priority.", failure);
    }

    [LinuxFact]
    public void Io_of_a_process_that_may_not_be_traced_reads_as_zero()
    {
        // As root without CAP_SYS_PTRACE (Docker's default), another user's io is denied on read; as a normal user it
        // is denied on open. Either way the process stays listed.
        if (ProcessNative.GetEffectiveUserId() != 0)
        {
            // Switching to another user (setpriv --clear-groups) needs root; a normal user's run cannot set this up.
            output.WriteLine("Skipped: needs root to start a process as another user.");
            return;
        }

        Process? child;
        try
        {
            child = Process.Start("setpriv", "--reuid=65534 --regid=65534 --clear-groups sleep 60");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            output.WriteLine("Skipped: setpriv is not installed.");
            return;
        }

        using (child)
        {
            try
            {
                Thread.Sleep(200); // setpriv execs sleep; let it switch user first.
                using var source = CreateLive();
                var processes = new List<ProcessCounters>();
                Assert.True(source.Read(processes));
                Assert.True(source.Read(processes));

                var counters = processes.Single(p => p.ProcessId == child.Id);
                Assert.Equal(0UL, counters.IoReadBytes);
                Assert.Equal(0UL, counters.IoWriteBytes);
                Assert.True(source.TryGetDetails(child.Id, counters.StartTimeTicks, out var details));
                Assert.Equal("nobody", details.UserName);
                Assert.Equal("sleep", details.Name);
            }
            finally
            {
                child.Kill();
                child.WaitForExit();
            }
        }
    }

    [Fact]
    public void Nice_values_and_messages_match_the_platform_contract()
    {
        Assert.Equal(19, LinuxProcessControl.NiceValue(ProcessPriority.Idle));
        Assert.Equal(10, LinuxProcessControl.NiceValue(ProcessPriority.BelowNormal));
        Assert.Equal(0, LinuxProcessControl.NiceValue(ProcessPriority.Normal));
        Assert.Equal(-5, LinuxProcessControl.NiceValue(ProcessPriority.AboveNormal));
        Assert.Equal(-10, LinuxProcessControl.NiceValue(ProcessPriority.High));
        Assert.Contains("CAP_SYS_NICE", LinuxProcessControl.DescribePriorityError(ProcessNative.EAcces, -10),
            StringComparison.Ordinal);
        Assert.Contains("another user", LinuxProcessControl.DescribeSignalError(ProcessNative.EPerm),
            StringComparison.Ordinal);
        Assert.Equal(LinuxProcessControl.ExitedMessage, LinuxProcessControl.DescribeSignalError(ProcessNative.ESrch));
    }

    /// <summary>CAP_SYS_NICE (linux/capability.h).</summary>
    private const int CapSysNice = 23;

    /// <summary>Whether this process has a capability in its effective set (<c>CapEff</c> of its status).</summary>
    private static bool HasCapability(int capability)
    {
        var line = File.ReadLines("/proc/self/status").First(l => l.StartsWith("CapEff:", StringComparison.Ordinal));
        var mask = ulong.Parse(line["CapEff:".Length..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (mask & (1UL << capability)) != 0;
    }

    private static LinuxProcessSource CreateLive()
    {
        var source = LinuxProcessSource.TryCreate(Live);
        Assert.NotNull(source);
        return source;
    }

    private static long StartTimeOf(LinuxProcessSource source, int processId)
    {
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        return processes.Single(p => p.ProcessId == processId).StartTimeTicks;
    }

    private static int NiceOf(int processId) => NiceOfFile($"/proc/{processId}/stat");

    private static int NiceOfFile(string statPath)
    {
        Assert.True(ProcPidParser.TryParseStat(File.ReadAllBytes(statPath), out var stat));
        return stat.Nice;
    }
}
