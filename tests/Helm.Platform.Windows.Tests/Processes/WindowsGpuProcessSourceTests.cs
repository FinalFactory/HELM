using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Helm.Core.Processes;
using Helm.Platform.Windows.Processes;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Processes;

[Collection(ProcessMeasurementGroup.Name)]
[SupportedOSPlatform("windows")]
public sealed class WindowsGpuProcessSourceTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Lists_gpu_processes_with_the_busiest_engine_and_memory()
    {
        using var source = WindowsGpuProcessSource.TryCreate(out var reason) ??
            throw new InvalidOperationException(reason);
        output.WriteLine($"reason: {reason ?? "(none)"}");
        Assert.Equal(ProcessFields.Gpu, source.Fields);
        var metrics = new Dictionary<int, ProcessMetrics>();
        Thread.Sleep(500);
        Assert.True(source.Read(metrics));

        output.WriteLine($"{metrics.Count} processes with a GPU context, {source.EngineInstances} engine instances");
        foreach (var (pid, m) in metrics.OrderByDescending(p => p.Value.GpuPercent).ThenByDescending(p => p.Value.GpuDedicatedBytes).Take(12))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {pid,6} {Name(pid),-28} {m.GpuPercent,6:F2} % {m.GpuEngine ?? "-",-14} dedicated {m.GpuDedicatedBytes / 1048576.0,8:F1} MiB shared {m.GpuSharedBytes / 1048576.0,8:F1} MiB"));
        }

        if (!Helm.Platform.Windows.Providers.GpuAdapters.Enumerate().Any(static a => a.IsHardware && a.IdKind == Helm.Platform.Windows.Providers.GpuIdKind.Pci))
        {
            output.WriteLine("No PCI hardware GPU on this machine; skipping non-empty GPU process assertion.");
            return;
        }

        Assert.NotEmpty(metrics);
        Assert.All(metrics.Values, m =>
        {
            Assert.InRange(m.GpuPercent, 0, 100);
            Assert.Equal(m.GpuPercent > 0, m.GpuEngine is not null);
            Assert.Equal(0UL, m.NetworkReceivedBytes);
        });

        // The desktop window manager composes the screen on a GPU and holds video memory for it.
        var dwm = Process.GetProcessesByName("dwm");
        try
        {
            using var current = Process.GetCurrentProcess();
            var mine = dwm.FirstOrDefault(p => p.SessionId == current.SessionId);
            if (mine is not null)
            {
                Assert.True(metrics.TryGetValue(mine.Id, out var m), "dwm.exe has no GPU instance");
                Assert.True(m.GpuDedicatedBytes + m.GpuSharedBytes > 0);
            }
        }
        finally
        {
            foreach (var process in dwm)
            {
                process.Dispose();
            }
        }
    }

    [WindowsFact]
    public void Steady_read_allocates_nothing_and_reports_its_cost()
    {
        using var source = WindowsGpuProcessSource.TryCreate(out var reason) ??
            throw new InvalidOperationException(reason);
        var metrics = new Dictionary<int, ProcessMetrics>();
        for (var i = 0; i < 5; i++)
        {
            Assert.True(source.Read(metrics));
        }

        // A new process (or a new engine type name) allocates once; the minimum over a few reads is the steady state.
        var minimum = long.MaxValue;
        for (var attempt = 0; attempt < 10 && minimum > 0; attempt++)
        {
            Thread.Sleep(50);
            var before = GC.GetAllocatedBytesForCurrentThread();
            source.Read(metrics);
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, minimum);

        const int Reads = 100;
        var stopwatch = Stopwatch.StartNew();
        var parsed = 0;
        for (var i = 0; i < Reads; i++)
        {
            source.Read(metrics);
            parsed += source.EngineNamesParsed;
        }

        stopwatch.Stop();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Read: {source.EngineInstances} engine instances, {metrics.Count} processes, " +
            $"{stopwatch.Elapsed.TotalMilliseconds / Reads:F3} ms wall per read, {parsed / (double)Reads:F1} names parsed per read"));
    }

    [WindowsFact]
    public void Read_after_dispose_fails_cleanly()
    {
        var source = WindowsGpuProcessSource.TryCreate(out var reason) ?? throw new InvalidOperationException(reason);
        source.Dispose();
        var metrics = new Dictionary<int, ProcessMetrics> { [1] = default };
        Assert.False(source.Read(metrics));
        Assert.Empty(metrics);
        source.Dispose();
    }

    private static string Name(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return "(exited)";
        }
    }
}
