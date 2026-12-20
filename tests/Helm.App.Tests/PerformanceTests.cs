using System.Diagnostics;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Helm.App.DesignData;
using Helm.App.Graphs;
using Helm.App.ViewModels;
using Helm.App.Views;
using Helm.Core.History;
using Helm.Core.Sensors;

namespace Helm.App.Tests;

/// <summary>
/// Measures the per-sample UI work against a real <see cref="HistoryStore"/> holding a full day. Bounds are loose
/// (CI machines are slow); the measured numbers are written to the test output.
/// </summary>
public sealed class PerformanceTests
{
    [Fact]
    public void Loading_a_graph_from_a_full_day_of_history_is_cheap()
    {
        var time = new ManualTimeProvider(TestData.Start - TimeSpan.FromDays(1));
        var signals = new SyntheticSignals(TestData.Start);
        using var provider = new SyntheticSensorProvider(signals, time, 4);
        using var sampler = new SensorSampler([provider], null, time);
        using var store = new HistoryStore(new HistoryStoreOptions { TimeProvider = time });
        sampler.AddSink(store);
        for (var i = 0; i < 86_400; i++)
        {
            sampler.SampleOnce();
            time.Advance(TimeSpan.FromSeconds(1));
        }

        var cpu = sampler.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!.Id;
        var vertices = new HistoryVertices();
        var now = time.GetUtcNow();
        vertices.Load(store, cpu, TimeAxis.Default, now, 800);

        var watch = Stopwatch.StartNew();
        const int Runs = 20;
        for (var i = 0; i < Runs; i++)
        {
            vertices.Load(store, cpu, TimeAxis.Default, now, 800);
        }

        var perLoad = watch.Elapsed.TotalMilliseconds / Runs;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"HistoryVertices.Load, 800 px, real store: {perLoad:F3} ms, {vertices.Count} vertices, {vertices.ReadCalls} reads");
        var gaps = 0;
        foreach (var value in vertices.Average)
        {
            gaps += double.IsNaN(value) ? 1 : 0;
        }

        Assert.True(gaps < 10, $"{gaps} of {vertices.Count} vertices are gaps in a full day of history");
        Assert.True(perLoad < 20, $"one graph load took {perLoad:F2} ms");
    }

    [AvaloniaFact]
    public void One_sample_updates_and_renders_the_overview_quickly()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var main = new MainViewModel(session);
        var window = new MainWindow(main) { Width = 1440, Height = 900 };
        window.Show();
        Pump();

        var watch = new Stopwatch();
        const int Runs = 20;
        for (var i = 0; i < Runs; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            session.Tick();
            watch.Start();
            Pump();
            watch.Stop();
        }

        var perSample = watch.Elapsed.TotalMilliseconds / Runs;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Overview update + layout + headless Skia raster render per sample: {perSample:F2} ms");

        // Breakdown: the synthetic history (computed, not stored) and the process list.
        var columns = new HistoryVertices();
        var cpu = session.Latest.Catalog.FindFirst(SensorRole.CpuTotalUtilization)!.Id;
        var split = Stopwatch.StartNew();
        columns.Load(session.History, cpu, TimeAxis.Default, session.Latest.Time, 760);
        TestContext.Current.TestOutputHelper?.WriteLine($"  synthetic history, one graph: {split.Elapsed.TotalMilliseconds:F2} ms");
        var table = new ProcessTableViewModel();
        split.Restart();
        table.Update(session.Processes);
        TestContext.Current.TestOutputHelper?.WriteLine($"  process table rebuild: {split.Elapsed.TotalMilliseconds:F2} ms");
        split.Restart();
        for (var i = 0; i < Runs; i++)
        {
            Pump();
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"  idle pump (no sample): {split.Elapsed.TotalMilliseconds / Runs:F2} ms");
        window.Close();
        Assert.True(perSample < 250, $"one sample took {perSample:F2} ms");
    }

    [AvaloniaFact]
    public void Managed_memory_does_not_grow_with_samples()
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var main = new MainViewModel(session);
        var window = new MainWindow(main) { Width = 1440, Height = 900 };
        window.Show();

        void Run(int samples)
        {
            for (var i = 0; i < samples; i++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                session.Tick();
                Pump();
            }
        }

        Run(100);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        Run(300);
        var after = GC.GetTotalMemory(forceFullCollection: true);
        window.Close();

        var growth = (after - before) / 1024.0;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Managed heap: {before / 1048576.0:F1} MiB after 100 samples, {after / 1048576.0:F1} MiB after 400 ({growth:F0} KiB growth)");
        Assert.True(growth < 1024, $"managed heap grew by {growth:F0} KiB over 300 samples");
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
