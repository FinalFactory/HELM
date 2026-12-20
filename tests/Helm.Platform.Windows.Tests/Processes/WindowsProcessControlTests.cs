using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Platform.Windows.Processes;

namespace Helm.Platform.Windows.Tests.Processes;

/// <summary>Control tests act only on a child process the test starts itself.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessControlTests
{
    private readonly WindowsProcessControl _control = new();

    [WindowsFact]
    public void Terminate_ends_the_child_process()
    {
        using var child = StartChild();
        var start = StartTicks(child);

        Assert.True(_control.TryTerminate(child.Id, start, out var failure), failure);

        Assert.Null(failure);
        Assert.True(child.WaitForExit(10_000));
        Assert.Equal(1, child.ExitCode);

        Assert.False(_control.TryTerminate(child.Id, start, out failure));
        Assert.Contains("no longer running", failure, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void A_wrong_start_time_protects_a_reused_pid()
    {
        using var child = StartChild();
        try
        {
            var wrong = StartTicks(child) - TimeSpan.TicksPerSecond;

            Assert.False(_control.TryTerminate(child.Id, wrong, out var failure));
            Assert.Contains("no longer running", failure, StringComparison.Ordinal);
            Assert.False(_control.TrySetPriority(child.Id, wrong, ProcessPriority.High, out failure));
            Assert.NotNull(failure);
            Assert.False(child.HasExited);
        }
        finally
        {
            Kill(child);
        }
    }

    [WindowsFact]
    public void Set_priority_changes_the_priority_class()
    {
        using var child = StartChild();
        try
        {
            var start = StartTicks(child);
            (ProcessPriority Priority, ProcessPriorityClass Expected)[] cases =
            [
                (ProcessPriority.Idle, ProcessPriorityClass.Idle),
                (ProcessPriority.BelowNormal, ProcessPriorityClass.BelowNormal),
                (ProcessPriority.AboveNormal, ProcessPriorityClass.AboveNormal),
                (ProcessPriority.High, ProcessPriorityClass.High),
                (ProcessPriority.Normal, ProcessPriorityClass.Normal),
            ];
            foreach (var (priority, expected) in cases)
            {
                Assert.True(_control.TrySetPriority(child.Id, start, priority, out var failure), failure);
                Assert.Null(failure);
                child.Refresh();
                Assert.Equal(expected, child.PriorityClass);
            }

            Assert.False(_control.TrySetPriority(child.Id, start, (ProcessPriority)99, out var unknown));
            Assert.Contains("Unknown priority", unknown, StringComparison.Ordinal);
        }
        finally
        {
            Kill(child);
        }
    }

    [WindowsFact]
    public void Protected_system_processes_fail_with_access_denied()
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));

        // csrss.exe is a protected process: even an elevated administrator cannot open it for termination.
        var csrss = processes.First(p => IsNamed(source, p, "csrss.exe"));

        Assert.False(_control.TryTerminate(csrss.ProcessId, csrss.StartTimeTicks, out var failure));
        Assert.Contains("access denied", failure, StringComparison.Ordinal);
        Assert.False(_control.TrySetPriority(csrss.ProcessId, csrss.StartTimeTicks, ProcessPriority.Idle,
            out failure));
        Assert.Contains("access denied", failure, StringComparison.Ordinal);
    }

    [WindowsFact]
    public void Pid_zero_and_unknown_pids_are_reported_as_not_running()
    {
        Assert.False(_control.TryTerminate(0, 0, out var failure));
        Assert.Contains("no longer running", failure, StringComparison.Ordinal);

        // Pids are multiples of 4; an odd one never exists.
        Assert.False(_control.TryTerminate(int.MaxValue, 0, out failure));
        Assert.Contains("no longer running", failure, StringComparison.Ordinal);
    }

    private static bool IsNamed(WindowsProcessSource source, ProcessCounters process, string name)
    {
        // Protected processes return false with a name-only record, so the record is checked, not the result.
        source.TryGetDetails(process.ProcessId, process.StartTimeTicks, out var details);
        return string.Equals(details?.Name, name, StringComparison.OrdinalIgnoreCase);
    }

    private static Process StartChild()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        return Process.Start(info) ?? throw new InvalidOperationException("ping did not start");
    }

    /// <summary>The child's start time as the source reports it (UTC ticks).</summary>
    private static long StartTicks(Process child)
    {
        using var source = WindowsProcessSource.Create();
        var processes = new List<ProcessCounters>();
        Assert.True(source.Read(processes));
        return Assert.Single(processes, p => p.ProcessId == child.Id).StartTimeTicks;
    }

    private static void Kill(Process child)
    {
        if (!child.HasExited)
        {
            child.Kill();
            child.WaitForExit(10_000);
        }
    }
}
