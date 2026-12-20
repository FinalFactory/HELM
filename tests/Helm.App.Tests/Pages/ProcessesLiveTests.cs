using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Helm.App.ViewModels;
using Helm.App.ViewModels.Pages;
using Helm.Core.Processes;
using Helm.Runtime;

namespace Helm.App.Tests.Pages;

/// <summary>
/// The Processes page on this machine's real process list (in-process session, settings in memory, nothing saved).
/// Opt-in with <c>HELM_LIVE_UI=1</c>: the data is whatever runs here, so it checks what fills, not exact values.
/// </summary>
public sealed class ProcessesLiveTests
{
    private static readonly string[] Columns =
    [
        "name", "pid", "status", "user", "cpu", "cpu-time", "memory", "memory-trend", "working-set", "disk",
        "network", "gpu", "gpu-engine", "power", "handles", "command-line",
    ];

    [AvaloniaFact]
    public void Live_processes_many_columns_and_details()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HELM_LIVE_UI") == "1",
            "Live UI check: set HELM_LIVE_UI=1 to run it on this machine.");

        var session = LocalSession.Start(new LocalSessionOptions { InMemory = true });
        var settings = session.Settings;
        settings.Display.ProcessColumns = [.. Columns];
        settings.Display.GroupProcesses = false;
        session.ApplySettings(settings);
        using var window = new PageWindow(session, "processes");
        var page = window.Page<ProcessesPageViewModel>();

        // Six process samples: CPU and rates need two, a memory trend three (five for its full window).
        var samples = 0;
        session.ProcessesUpdated += () => Interlocked.Increment(ref samples);
        var wait = Stopwatch.StartNew();
        while (Volatile.Read(ref samples) < 6 && wait.Elapsed < TimeSpan.FromSeconds(40))
        {
            Thread.Sleep(100);
            PageWindow.Pump();
        }

        PageWindow.Pump();
        var snapshot = page.Table.Snapshot;
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"{snapshot.Processes.Count} processes after {samples} samples; fields: {snapshot.Fields}");
        output?.WriteLine($"  with extended values: {snapshot.Processes.Count(p => p.Extended is not null)}; " +
            $"with a command line: {snapshot.Processes.Count(p => p.CommandLine is not null)}; " +
            $"package power: {page.Table.PackagePowerWatts:F1} W");
        Assert.True(snapshot.Processes.Count > 50);
        output?.WriteLine("  memory trends: " + string.Join(", ", page.Table.Rows.GroupBy(static r => r.MemoryTrend)
            .OrderBy(static g => g.Key).Select(static g => g.Key + " " + g.Count())));
        Screenshots.Save(window.Window);

        // The growing ones first: the trend column with its arrows and rates.
        page.Table.SortCommand.Execute(ProcessColumn.MemoryTrend);
        PageWindow.Pump();
        Screenshots.Save(window.Window, "Live_processes_memory_trend");
        page.Table.SortCommand.Execute(ProcessColumn.Cpu);

        // Our own process: its command line is always readable without elevation.
        var self = Environment.ProcessId;
        Assert.True(page.ShowProcess(self), "the test process is in the list");
        PageWindow.Pump();
        output?.WriteLine($"  own process command line: {page.Details.CommandLineText}");
        Assert.True(page.Details.HasCommandLine, "the own process's command line is shown");
        Assert.Contains("Helm.App.Tests", page.Details.CommandLineText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(page.Details.CommandLineText, window.Find<SelectableTextBlock>("CommandLineText").Text);
        foreach (var section in page.Details.Sections)
        {
            output?.WriteLine("  " + section.Title + ": " +
                string.Join(", ", section.Facts.Select(f => f.Label + " " + f.Text)));
        }

        Screenshots.Save(window.Window, "Live_processes_details");

        // The cost of one update with this machine's list, without the view.
        var table = new ProcessTableViewModel { Layout = page.Table.Layout, Mode = ProcessListMode.Flat };
        table.Update(snapshot);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            table.Update(snapshot);
        }

        output?.WriteLine($"  table rebuild ({snapshot.Processes.Count} processes, {Columns.Length} columns, " +
            $"flat): {watch.Elapsed.TotalMilliseconds / 20:F2} ms");
    }

    /// <summary>
    /// How steady the memory trend is on this machine: a table fed by an in-process session at the fast process
    /// interval for about a minute (30 samples at 2 s), counting processes whose arrow flips between up and down, and
    /// processes that clearly grew over the minute (more than max(4 MiB, 2 %)) but read "growing" on few samples.
    /// Opt-in like the test above; prints the numbers, asserts only that trends were computed.
    /// </summary>
    [Fact]
    public void Live_memory_trend_stability()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HELM_LIVE_UI") == "1",
            "Live check: set HELM_LIVE_UI=1 to run it on this machine.");

        using var session = LocalSession.Start(new LocalSessionOptions { InMemory = true });
        session.ProcessesVisible = true;
        var table = new ProcessTableViewModel
        {
            Mode = ProcessListMode.Flat, Layout = ProcessColumnLayout.FromKeys(["name", "memory", "memory-trend"]),
        };
        var history = new Dictionary<(int, long), List<(ProcessTrend Trend, ulong Bytes)>>();
        var last = DateTimeOffset.MinValue;
        var wait = Stopwatch.StartNew();
        var samples = 0;
        while (samples < 30 && wait.Elapsed < TimeSpan.FromSeconds(120))
        {
            Thread.Sleep(200);
            var snapshot = session.Processes;
            if (snapshot.Time <= last)
            {
                continue;
            }

            last = snapshot.Time;
            samples++;
            table.Update(snapshot);
            foreach (var row in table.Rows)
            {
                var key = (row.Process.ProcessId, row.Process.StartTimeTicks);
                if (!history.TryGetValue(key, out var list))
                {
                    history[key] = list = [];
                }

                list.Add((row.MemoryTrend, row.Process.PrivateBytes));
            }
        }

        var output = TestContext.Current.TestOutputHelper;
        var tracked = history.Values.Where(static l => l.Count >= 10).ToList();
        var both = tracked.Count(static l => l.Any(static s => s.Trend == ProcessTrend.Up) &&
            l.Any(static s => s.Trend == ProcessTrend.Down));
        int Flips(List<(ProcessTrend Trend, ulong Bytes)> l)
        {
            var flips = 0;
            ProcessTrend? previous = null;
            foreach (var (trend, _) in l)
            {
                if (trend is ProcessTrend.Up or ProcessTrend.Down or ProcessTrend.Flat)
                {
                    if (previous is { } p && p != trend)
                    {
                        flips++;
                    }

                    previous = trend;
                }
            }

            return flips;
        }

        var unsteady = tracked.Count(l => Flips(l) * 3 >= l.Count);
        var grew = tracked.Where(static l => (double)l[^1].Bytes - l[0].Bytes >
            Math.Max(4 * 1024 * 1024, 0.02 * l[0].Bytes)).ToList();
        var missed = grew.Count(static l => l.Skip(4).Count(static s => s.Trend == ProcessTrend.Up) * 4 <=
            l.Skip(4).Count());
        output?.WriteLine($"{samples} samples over {wait.Elapsed.TotalSeconds:F0} s, {tracked.Count} processes seen in " +
            $">= 10 samples; up and down within the run: {both}; changed state on >= a third of samples: {unsteady}; " +
            $"grew > max(4 MiB, 2 %): {grew.Count}, of those 'up' on <= 25 % of samples after the fifth: {missed}");
        Assert.True(samples >= 10, $"{samples} samples");
        Assert.Contains(tracked, static l => l[^1].Trend is ProcessTrend.Up or ProcessTrend.Down or ProcessTrend.Flat);
    }
}
