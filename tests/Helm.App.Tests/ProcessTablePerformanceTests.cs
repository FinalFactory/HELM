using System.Diagnostics;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Helm.App.Tests.Pages;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.Core.Processes;
using Helm.Runtime.Settings;

namespace Helm.App.Tests;

/// <summary>
/// The Processes page with a machine-sized list (750 processes, flat, many columns): what one process sample costs
/// on the UI thread (update + layout + headless Skia render) and how much it allocates. The numbers go to the test
/// output; the bounds are loose because test machines are slow and busy.
/// </summary>
public sealed class ProcessTablePerformanceTests
{
    internal const int ProcessCount = 750;

    /// <summary>About fifteen columns, as a user who opened the column chooser would show them.</summary>
    internal static readonly string[] ManyColumns =
    [
        "name", "pid", "status", "user", "cpu", "cpu-time", "memory", "memory-trend", "working-set", "disk",
        "network", "gpu", "threads", "handles", "io-read",
    ];

    /// <summary>The columns the list had before the Task-Manager-level ones (for before/after comparisons).</summary>
    internal static readonly string[] ClassicColumns =
        ["name", "pid", "cpu", "memory", "working-set", "threads", "handles", "io-read", "io-write", "user", "path"];

    [AvaloniaFact]
    public void A_750_process_sample_with_15_columns_stays_cheap()
    {
        var result = Measure(ManyColumns);
        Assert.True(result.PerSampleMs < 250, result.ToString());
    }

    [AvaloniaFact]
    public void A_750_process_sample_with_the_classic_columns_stays_cheap()
    {
        var result = Measure(ClassicColumns);
        Assert.True(result.PerSampleMs < 250, result.ToString());
    }

    [AvaloniaFact]
    public void A_750_process_sample_with_every_column_stays_cheap()
    {
        var result = Measure([.. ProcessColumns.All.Select(ProcessColumns.Key)]);
        Assert.True(result.PerSampleMs < 400, result.ToString());
    }

    internal sealed record Result(int Columns, int Rows, double PerSampleMs, double RebuildMs, double LayoutMs,
        double RenderMs, long PerSampleBytes, double DetachedMs, long DetachedBytes)
    {
        public override string ToString() =>
            $"{ProcessCount} processes, {Columns} columns, {Rows} rows (flat): {PerSampleMs:F2} ms per sample " +
            $"(rebuild {RebuildMs:F2} + jobs/layout {LayoutMs:F2} + render {RenderMs:F2}), " +
            $"{PerSampleBytes / 1024} KiB allocated per sample; rebuild without a view {DetachedMs:F2} ms, " +
            $"{DetachedBytes / 1024} KiB";
    }

    internal static Result Measure(string[] keys)
    {
        var settings = new HelmSettings();
        settings.Display.ProcessColumns = [.. keys];
        settings.Display.GroupProcesses = false;
        using var window = new PageWindow(new PageFakeSession(new PageFakeOptions { Settings = settings }),
            "processes");
        var page = window.Page<ProcessesPageViewModel>();
        var time = ProcessFixtures.Time;
        for (var i = 0; i < 10; i++)
        {
            // Warm up: containers, caches, JIT.
            window.Session.Publish(ProcessLoad.Create(time.AddSeconds(i), ProcessCount, i));
            PageWindow.Pump();
        }

        const int Runs = 30;
        var snapshots = Enumerable.Range(0, Runs)
            .Select(i => ProcessLoad.Create(time.AddSeconds(20 + i), ProcessCount, 20 + i))
            .ToArray();
        Helm.App.Diagnostics.PerfCounters.Enabled = true;
        var rowsBefore = Helm.App.Diagnostics.PerfCounters.Read(Helm.App.Diagnostics.PerfCounter.InlineBarRender);
        var rebuild = new Stopwatch();
        var layout = new Stopwatch();
        var render = new Stopwatch();
        long bytes = 0;
        foreach (var snapshot in snapshots)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            rebuild.Start();
            page.Table.Update(snapshot);
            rebuild.Stop();
            layout.Start();
            Dispatcher.UIThread.RunJobs();
            layout.Stop();
            render.Start();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            render.Stop();
            bytes += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var rowsAfter = Helm.App.Diagnostics.PerfCounters.Read(Helm.App.Diagnostics.PerfCounter.InlineBarRender);
        Helm.App.Diagnostics.PerfCounters.Enabled = false;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"  row cell drawing: {(rowsAfter.Calls - rowsBefore.Calls) / (double)Runs:F0} rows, " +
            $"{(rowsAfter.Milliseconds - rowsBefore.Milliseconds) / Runs:F2} ms, " +
            $"{(rowsAfter.Bytes - rowsBefore.Bytes) / Runs / 1024} KiB per sample");
        var detached = new ProcessTableViewModel
        {
            AllowExpand = true, Layout = page.Table.Layout, Mode = ProcessListMode.Flat,
        };
        detached.Update(snapshots[0]);
        var detachedBefore = GC.GetAllocatedBytesForCurrentThread();
        var alone = Stopwatch.StartNew();
        foreach (var snapshot in snapshots)
        {
            detached.Update(snapshot);
        }

        alone.Stop();
        var detachedBytes = GC.GetAllocatedBytesForCurrentThread() - detachedBefore;
        var total = rebuild.Elapsed + layout.Elapsed + render.Elapsed;
        var result = new Result(page.Table.Layout.Columns.Count, page.Table.Rows.Count,
            total.TotalMilliseconds / Runs, rebuild.Elapsed.TotalMilliseconds / Runs,
            layout.Elapsed.TotalMilliseconds / Runs, render.Elapsed.TotalMilliseconds / Runs, bytes / Runs,
            alone.Elapsed.TotalMilliseconds / Runs, detachedBytes / Runs);
        TestContext.Current.TestOutputHelper?.WriteLine(result.ToString());
        return result;
    }
}

/// <summary>
/// A machine-sized process list whose values move a little every sample, like a real one: a seventh of the
/// processes are busy, the rest idle; every process carries the Task-Manager-level values.
/// </summary>
internal static class ProcessLoad
{
    private const double MiB = 1024 * 1024;

    public static ProcessSnapshot Create(DateTimeOffset time, int count, int sample)
    {
        var processes = new ProcessInfo[count];
        var start = (time - TimeSpan.FromHours(6)).UtcTicks;
        for (var i = 0; i < count; i++)
        {
            var pid = 1000 + i * 4;
            var name = "proc-" + (i % 90).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var wave = Math.Sin((sample + i) * 0.7) * 0.5 + 0.5;
            var cpu = i % 7 == 0 ? 3 * wave : 0.05 * wave;
            var memory = (20 + i % 300) * MiB * (1 + 0.02 * wave);
            var extended = new ProcessExtendedInfo
            {
                CpuTime = TimeSpan.FromSeconds(100 + i + sample * cpu),
                PeakWorkingSetBytes = (ulong)(memory * 1.6),
                PrivateBytesDelta = (long)(memory * 0.004 * (wave - 0.5)),
                WorkingSetDelta = (long)(memory * 0.003 * (wave - 0.5)),
                PageFaultRate = cpu * 300,
                CommitBytes = (ulong)(memory * 1.2),
                PagedPoolBytes = 300_000,
                NonPagedPoolBytes = 40_000,
                BasePriority = 8,
                SessionId = 1,
                IoOtherRate = cpu * 2_000,
                IoReadOperationRate = cpu * 10,
                IoWriteOperationRate = cpu * 3,
                IoOtherOperationRate = cpu * 20,
                GpuPercent = i % 11 == 0 ? 4 * wave : 0,
                GpuEngine = i % 11 == 0 ? "3D" : null,
                NetworkReceiveRate = i % 13 == 0 ? 50_000 * wave : 0,
                NetworkSendRate = i % 13 == 0 ? 5_000 * wave : 0,
                IsElevated = false,
                Architecture = ProcessArchitecture.X64,
                Description = name,
            };
            processes[i] = new ProcessInfo(pid, 4, start + i, name, "C:\\Program Files\\App\\" + name + ".exe",
                "flo", name, cpu, (ulong)(memory * 1.3), (ulong)memory, 8 + i % 40, 200 + i % 900,
                cpu * 40_000, cpu * 9_000, "\"C:\\Program Files\\App\\" + name + ".exe\" --type=worker",
                Extended: extended);
        }

        return new ProcessSnapshot(time, ExtendedFixtures.AllFields, processes);
    }
}
