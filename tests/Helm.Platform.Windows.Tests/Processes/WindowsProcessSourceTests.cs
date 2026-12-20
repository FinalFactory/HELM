using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Platform.Windows.Processes;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Processes;

/// <summary>Tests that measure CPU time or cost run alone, so other tests do not distort them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessMeasurementGroup
{
    public const string Name = "Process measurements";
}

[Collection(ProcessMeasurementGroup.Name)]
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessSourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Read_lists_every_process_except_idle_with_plausible_counters()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();

        Assert.True(source.Read(processes));

        output.WriteLine($"{processes.Count} processes, buffer {source.BufferBytes / 1024} KiB");
        Assert.True(processes.Count > 50, $"only {processes.Count} processes");
        Assert.DoesNotContain(processes, p => p.ProcessId == 0);
        Assert.Equal(processes.Count, processes.Select(p => (p.ProcessId, p.StartTimeTicks)).Distinct().Count());

        var system = Assert.Single(processes, p => p.ProcessId == 4);
        Assert.True(system.ThreadCount > 0);
        Assert.True(system.CpuTimeTicks > 0);

        using var current = Process.GetCurrentProcess();
        var self = Assert.Single(processes, p => p.ProcessId == Environment.ProcessId);
        Assert.Equal(current.StartTime.ToUniversalTime().Ticks, self.StartTimeTicks);
        Assert.True(self.ThreadCount > 1);
        Assert.True(self.HandleCount > 10);
        Assert.True(self.WorkingSetBytes > 1024 * 1024);
        Assert.True(self.PrivateBytes > 1024 * 1024);
        Assert.True(self.CpuTimeTicks > 0);
        Assert.True(self.IoReadBytes > 0, "loading assemblies reads files");
        Assert.NotEqual(0, self.ParentProcessId);

        // The kernel's CPU time for this process matches what .NET reads through GetProcessTimes (taken after the
        // snapshot, so it can only be larger).
        Assert.InRange((long)self.CpuTimeTicks, 1, current.TotalProcessorTime.Ticks);
    }

    [WindowsFact]
    public void System_process_is_listed_with_its_boot_time_and_name()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var system = Assert.Single(processes, p => p.ProcessId == 4);

        // System starts at boot: before this test host, and within the last year.
        using var current = Process.GetCurrentProcess();
        Assert.InRange(system.StartTimeTicks, DateTime.UtcNow.AddYears(-1).Ticks,
            current.StartTime.ToUniversalTime().Ticks);
        source.TryGetDetails(4, system.StartTimeTicks, out var details);

        Assert.NotNull(details);
        Assert.Equal("System", details.Name);
        Assert.Null(details.ExecutablePath);
    }

    [WindowsFact]
    public void Details_of_the_current_process_are_complete()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var self = Assert.Single(processes, p => p.ProcessId == Environment.ProcessId);

        Assert.True(source.TryGetDetails(self.ProcessId, self.StartTimeTicks, out var details));

        output.WriteLine($"{details.Name} | {details.ExecutablePath} | {details.UserName} | {details.CommandLine}");
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), details.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Environment.ProcessPath, details.ExecutablePath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Environment.UserName, details.UserName, StringComparer.OrdinalIgnoreCase);
        // Environment.CommandLine is rebuilt from the parsed arguments; the PEB holds the raw GetCommandLineW text.
        Assert.Equal(ProcessTestNatives.CurrentCommandLine(), details.CommandLine);
    }

    [WindowsFact]
    public void A_command_line_longer_than_the_initial_buffer_is_read_completely()
    {
        var tail = new string('x', 6_000);
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c ping -n 30 127.0.0.1 >nul & rem " + tail)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("cmd did not start");
        try
        {
            using var source = WindowsProcessSource.Create();
            var processes = new List<ProcessCounters>();
            Assert.True(source.Read(processes));
            var counters = Assert.Single(processes, p => p.ProcessId == child.Id);

            Assert.True(source.TryGetDetails(child.Id, counters.StartTimeTicks, out var details));

            Assert.NotNull(details.CommandLine);
            Assert.EndsWith(tail, details.CommandLine, StringComparison.Ordinal);
            Assert.Contains("cmd.exe", details.CommandLine, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit(10_000);
        }
    }

    [WindowsFact]
    public void Details_with_a_wrong_start_time_are_refused()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        var self = Assert.Single(processes, p => p.ProcessId == Environment.ProcessId);

        Assert.False(source.TryGetDetails(self.ProcessId, self.StartTimeTicks + 1, out var details));
        Assert.Null(details);
    }

    [WindowsFact]
    public void Details_of_other_users_processes_degrade_to_null_fields_without_failing()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));

        var withPath = 0;
        var withUser = 0;
        var withCommandLine = 0;
        var nameOnly = 0;
        var stopwatch = Stopwatch.StartNew();
        foreach (var process in processes)
        {
            source.TryGetDetails(process.ProcessId, process.StartTimeTicks, out var details);
            if (details is null)
            {
                continue; // exited between the read and now
            }

            Assert.False(string.IsNullOrEmpty(details.Name));
            withPath += details.ExecutablePath is null ? 0 : 1;
            withUser += details.UserName is null ? 0 : 1;
            withCommandLine += details.CommandLine is null ? 0 : 1;
            nameOnly += details.ExecutablePath is null && details.UserName is null ? 1 : 0;
        }

        stopwatch.Stop();
        output.WriteLine($"{processes.Count} processes: path {withPath}, user {withUser}, command line " +
            $"{withCommandLine}, name only {nameOnly}; {stopwatch.Elapsed.TotalMilliseconds:F1} ms for all details");
        Assert.True(withPath > processes.Count / 2);
        Assert.True(withUser > 0);
    }

    [WindowsFact]
    public void Warm_read_allocates_nothing_and_reports_its_cost()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        for (var i = 0; i < 5; i++)
        {
            Assert.True(source.Read(processes));
        }

        // A new process allocates its name once, so a busy machine can make one read allocate; the minimum over a
        // few reads shows the steady state.
        var minimum = long.MaxValue;
        for (var attempt = 0; attempt < 10 && minimum > 0; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            source.Read(processes);
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, minimum);

        const int Reads = 200;
        var stopwatch = Stopwatch.StartNew();
        var cpuBefore = ProcessTestNatives.CurrentThreadCpuTime();
        for (var i = 0; i < Reads; i++)
        {
            source.Read(processes);
        }

        var cpu = ProcessTestNatives.CurrentThreadCpuTime() - cpuBefore;
        stopwatch.Stop();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Read: {processes.Count} processes, {stopwatch.Elapsed.TotalMilliseconds / Reads:F3} ms wall, " +
            $"{cpu.TotalMilliseconds / Reads:F3} ms CPU per read, buffer {source.BufferBytes / 1024} KiB"));
        Assert.True(stopwatch.Elapsed.TotalMilliseconds / Reads < 250); // sanity only; the cost is reported above
    }

    [WindowsFact]
    public void Tracker_measures_a_busy_thread_as_one_core_share()
    {
        // The busy thread runs in a child process (cmd spinning in an endless FOR loop), so load from other tests in
        // this test host cannot distort the measurement.
        using var spinner = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c \"for /L %i in (1,0,2) do @rem\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("cmd did not start");
        try
        {
            using var source = WindowsProcessSource.Create();
            var logical = Environment.ProcessorCount;
            using var tracker = new ProcessTracker(source, logical) { Interval = TimeSpan.Zero };
            using var sampler = SamplerFor(tracker);
            // Under load cmd (and its console host) can take a while to start spinning: on a busy shared desktop
            // console processes have been seen to stall for over a minute before running.
            var wait = Stopwatch.StartNew();
            while (spinner.TotalProcessorTime < TimeSpan.FromMilliseconds(50) && wait.Elapsed < TimeSpan.FromSeconds(90))
            {
                Thread.Sleep(20);
                spinner.Refresh();
            }

            Tick(sampler);
            spinner.Refresh();
            var before = spinner.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            Thread.Sleep(1_000);
            Tick(sampler);
            spinner.Refresh();
            var used = spinner.TotalProcessorTime - before;
            var elapsed = clock.Elapsed;

            var processes = tracker.Latest.Processes;
            var child = processes.Single(p => p.ProcessId == spinner.Id);
            var core = 100.0 / logical;
            var expected = used / elapsed / logical * 100;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Spinning cmd: {child.CpuPercent:F3} % of {logical} logical processors = " +
                $"{child.CpuPercent / core:F3} cores (GetProcessTimes over about the same window: {expected / core:F3}); " +
                $"{processes.Count} processes, {tracker.Latest.ThreadCount} threads"));

            // One spinning thread uses at most one core. Other agents' builds on the same machine can take part of
            // it, so the value is checked against an independent reading over (almost) the same window, not
            // against exactly one core. The windows differ by up to one read (~25 ms of ~1 s when the machine is
            // quiet, much more under load), hence the tolerance.
            Assert.InRange(child.CpuPercent, 0.05 * core, 1.05 * core);
            Assert.InRange(child.CpuPercent, expected * 0.75, expected * 1.25);
            Assert.Equal(Environment.ProcessId, child.ParentProcessId);
            Assert.Equal("cmd.exe", child.Name, StringComparer.OrdinalIgnoreCase);

            var self = processes.Single(p => p.ProcessId == Environment.ProcessId);
            Assert.Equal(Environment.ProcessPath, self.ExecutablePath, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(Environment.ProcessPath!.ToUpperInvariant(), self.GroupKey);
            var named = processes.Count(p => p.Name.Length > 0);
            Assert.True(named == processes.Count, $"{processes.Count - named} processes without a name");
        }
        finally
        {
            spinner.Kill();
            spinner.WaitForExit(10_000);
        }
    }

    [WindowsFact]
    public void Tracker_read_cost_and_allocation_with_the_real_source()
    {
        using var source = WindowsProcessSource.Create();
        using var tracker = new ProcessTracker(source, Environment.ProcessorCount) { Interval = TimeSpan.Zero };
        using var sampler = SamplerFor(tracker);
        for (var i = 0; i < 3; i++)
        {
            Tick(sampler);
        }

        const int Reads = 50;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < Reads; i++)
        {
            Tick(sampler);
        }

        stopwatch.Stop();
        var bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / Reads;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Tracker read: {tracker.Latest.Processes.Count} processes, {stopwatch.Elapsed.TotalMilliseconds / Reads:F3} ms, " +
            $"{bytes} bytes per read ({(double)bytes / tracker.Latest.Processes.Count:F1} per process)"));
        Assert.True(stopwatch.Elapsed.TotalMilliseconds / Reads < 250); // sanity only; the cost is reported above
    }

    /// <summary>
    /// Runs one sampler tick with the tracker as its only sink. SampleFrame's constructor is internal to Helm.Core;
    /// a sampler without providers publishes real (empty) frames, as in production.
    /// </summary>
    private static void Tick(SensorSampler sampler) => sampler.SampleOnce();

    private static SensorSampler SamplerFor(ProcessTracker tracker)
    {
        var sampler = new SensorSampler([]);
        sampler.AddSink(tracker);
        return sampler;
    }
}

internal static partial class ProcessTestNatives
{
    public static unsafe string CurrentCommandLine() => new(GetCommandLine());

    /// <summary>CPU time of the calling thread only, so parallel tests do not count.</summary>
    public static TimeSpan CurrentThreadCpuTime() =>
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)
            ? TimeSpan.FromTicks(kernel + user)
            : throw new InvalidOperationException("GetThreadTimes failed.");

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel,
        out long user);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCommandLineW")]
    private static unsafe partial char* GetCommandLine();
}
