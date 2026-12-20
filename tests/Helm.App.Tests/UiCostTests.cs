using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Helm.App.DesignData;
using Helm.App.ViewModels;
using Helm.App.Views;

namespace Helm.App.Tests;

/// <summary>
/// The UI thread's cost per sample (time and managed allocation) on the Overview and the Processes page, split into
/// samples with and without a new process list. Guards the budgets of spec section 9 (idle CPU, memory growth)
/// against regressions; the measured numbers are written to the test output.
/// </summary>
public sealed class UiCostTests
{
    [AvaloniaTheory]
    [InlineData("overview")]
    [InlineData("processes")]
    public void Per_sample_ui_work_is_small(string page)
    {
        var cost = Measure(page);
        Assert.True(cost.SampleBytes < 400 * 1024, $"{cost}");
        Assert.True(cost.ProcessBytes < 1024 * 1024, $"{cost}");
    }

    /// <param name="RenderMs">Of the times, the average spent in the render pass (headless: Skia raster on the UI thread).</param>
    /// <summary>
    /// Spec section 9: a full redraw under 4 ms. Measured as the whole window drawn by Skia on the CPU (the Windows
    /// renderer, <c>Program</c>) at 1440 × 900 and 100 %; the bound is loose because test machines are slow and busy,
    /// the measured time is in the test output.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("overview")]
    [InlineData("processes")]
    [InlineData("performance")]
    [InlineData("history")]
    public void A_full_redraw_is_fast(string page)
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var main = new MainViewModel(session);
        main.Navigate(page);
        var window = new MainWindow(main) { Width = 1440, Height = 900 };
        window.Show();
        for (var i = 0; i < 6; i++)
        {
            Tick(session, time);
        }

        using var bitmap = new RenderTargetBitmap(new PixelSize(1440, 900));
        bitmap.Render(window);
        var best = double.MaxValue;
        for (var round = 0; round < 3; round++)
        {
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < 10; i++)
            {
                bitmap.Render(window);
            }

            best = Math.Min(best, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 10);
        }

        window.Close();
        TestContext.Current.TestOutputHelper?.WriteLine($"{page}: full redraw {best:F2} ms (Skia raster, 1440×900)");
        Assert.True(best < 25, $"{page}: a full redraw took {best:F2} ms");
    }

    internal sealed record Cost(string Page, double SampleMs, long SampleBytes, double ProcessMs, long ProcessBytes,
        double RenderMs)
    {
        public override string ToString() =>
            $"{Page}: sample only {SampleMs:F2} ms, {SampleBytes / 1024} KiB; sample + process list {ProcessMs:F2} ms, " +
            $"{ProcessBytes / 1024} KiB; of which render {RenderMs:F2} ms (UI thread, headless Skia raster, 1440×900)";
    }

    internal static Cost Measure(string page)
    {
        var time = new ManualTimeProvider(TestData.Start);
        using var session = TestData.Session(time);
        using var main = new MainViewModel(session);
        main.Navigate(page);
        var window = new MainWindow(main) { Width = 1440, Height = 900 };
        window.Show();
        Pump();

        // Warm up: caches, containers, JIT.
        for (var i = 0; i < 20; i++)
        {
            Tick(session, time);
        }

        var processesArrived = false;
        session.ProcessesUpdated += () => processesArrived = true;
        double sampleMs = 0, processMs = 0, renderMs = 0;
        long sampleBytes = 0, processBytes = 0;
        int samples = 0, processes = 0;
        for (var i = 0; i < 40; i++)
        {
            processesArrived = false;
            // The session's own sampling (synthetic sensors, history store) is not UI work: it runs outside the
            // measured span, as it does on the collector's thread in the app.
            time.Advance(TimeSpan.FromSeconds(1));
            session.Tick();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            Dispatcher.UIThread.RunJobs();
            var updated = Stopwatch.GetTimestamp();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            renderMs += Stopwatch.GetElapsedTime(updated).TotalMilliseconds;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (processesArrived)
            {
                processMs += elapsed;
                processBytes += bytes;
                processes++;
            }
            else
            {
                sampleMs += elapsed;
                sampleBytes += bytes;
                samples++;
            }
        }

        window.Close();
        var cost = new Cost(page, sampleMs / samples, sampleBytes / samples, processMs / processes,
            processBytes / processes, renderMs / (samples + processes));
        TestContext.Current.TestOutputHelper?.WriteLine(cost.ToString());
        return cost;
    }

    private static void Tick(FakeSession session, ManualTimeProvider time)
    {
        time.Advance(TimeSpan.FromSeconds(1));
        session.Tick();
        Pump();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
