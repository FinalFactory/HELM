using System.Diagnostics;
using System.Runtime.Versioning;
using Helm.Core.Diagnosis;
using Helm.Platform.Windows.Diagnosis;
using Helm.Platform.Windows.Tests.Sources;
using Xunit.Abstractions;

namespace Helm.Platform.Windows.Tests.Diagnosis;

/// <summary>
/// One class, so its tests run one after another: the idle-desktop test must not see the deliberately hung window.
/// </summary>
[SupportedOSPlatform("windows")]
public class WindowsHangDetectorTests(ITestOutputHelper output)
{
    [WindowsFact]
    public void Detection_delay_states_the_windows_hung_threshold()
    {
        // Incidents add this to the observed duration and say "at least".
        Assert.Equal(TimeSpan.FromSeconds(5), ((IHangDetector)new WindowsHangDetector()).DetectionDelay);
    }

    /// <summary>
    /// Other applications on a developer desktop may really be hung (a busy Unity editor was, during development),
    /// so only this process is required to be responsive; every other report must at least be well-formed.
    /// </summary>
    [WindowsFact]
    public void A_responsive_desktop_reports_nothing_of_this_process_and_only_well_formed_windows()
    {
        var detector = new WindowsHangDetector();
        var hung = new List<HungWindow> { new(1, "stale", null) };

        detector.FindHungWindows(hung);

        output.WriteLine($"{detector.LastWindowCount} top-level windows");
        foreach (var window in hung)
        {
            output.WriteLine("hung: " + window);
        }

        Assert.True(detector.LastWindowCount > 0);
        Assert.DoesNotContain(hung, w => w.ProcessName == "stale");
        Assert.DoesNotContain(hung, w => w.ProcessId == Environment.ProcessId);
        Assert.All(hung, w =>
        {
            Assert.True(w.ProcessId > 0);
            Assert.False(string.IsNullOrWhiteSpace(w.ProcessName));
        });
    }

    /// <summary>
    /// Detection, record reuse and recovery are checked with a detector limited to this process's windows: on a shared
    /// desktop other applications hang and recover at any time (each new hang is a new record, which allocates), and
    /// that must not decide this test. The unfiltered detector must find the same window too.
    /// </summary>
    [WindowsFact]
    public void Finds_a_window_whose_thread_stops_reading_messages_and_forgets_it_when_it_recovers()
    {
        var title = "HELM hang test " + Guid.NewGuid().ToString("N");
        using var window = new HungWindowThread(title);
        var detector = new WindowsHangDetector(initialCapacity: 512, onlyProcessId: Environment.ProcessId);
        var hung = new List<HungWindow>();

        detector.FindHungWindows(hung);
        Assert.DoesNotContain(hung, w => w.WindowTitle == title);

        window.Hang();
        var watch = Stopwatch.StartNew();
        HungWindow? found = null;
        while (found is null && watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            Thread.Sleep(250);
            detector.FindHungWindows(hung);
            found = hung.Find(w => w.WindowTitle == title);
        }

        output.WriteLine($"reported hung after {watch.Elapsed.TotalSeconds:F1} s: {found}");
        Assert.NotNull(found);
        Assert.Equal(Environment.ProcessId, found.ProcessId);
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), found.ProcessName, ignoreCase: true);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(15));
        // Only this process's window is in the filtered report.
        Assert.Equal(found, Assert.Single(hung));

        // The real, unfiltered detector sees it among the whole desktop, and polling stays quick while it is hung
        // (nothing is sent to the hung window).
        var desktop = new WindowsHangDetector();
        var desktopHung = new List<HungWindow>();
        var poll = Stopwatch.StartNew();
        desktop.FindHungWindows(desktopHung);
        poll.Stop();
        output.WriteLine($"whole desktop: {desktop.LastWindowCount} windows, {desktopHung.Count} hung, poll " +
            $"{poll.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Contains(desktopHung, w => w.WindowTitle == title && w.ProcessId == Environment.ProcessId);
        Assert.True(poll.Elapsed < TimeSpan.FromSeconds(1), $"poll took {poll.Elapsed.TotalMilliseconds} ms");

        // A window that stays hung keeps its record: polling allocates nothing.
        detector.FindHungWindows(hung);
        Assert.Same(found, hung.Find(w => w.WindowTitle == title));
        var allocated = SourceTestHelpers.MeasureAllocations(() => detector.FindHungWindows(hung), iterations: 20);
        Assert.Equal(0, allocated);
        Assert.Same(found, Assert.Single(hung));

        window.Resume();
        watch.Restart();
        do
        {
            Thread.Sleep(100);
            detector.FindHungWindows(hung);
        }
        while (hung.Exists(w => w.WindowTitle == title) && watch.Elapsed < TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(hung, w => w.WindowTitle == title);
    }

    [WindowsFact]
    public void Grows_its_window_buffer_when_there_are_more_windows()
    {
        var small = new WindowsHangDetector(initialCapacity: 1);
        var hung = new List<HungWindow>();

        small.FindHungWindows(hung);
        var first = small.LastWindowCount;
        small.FindHungWindows(hung);

        Assert.True(first > 1, $"only {first} windows");
        Assert.InRange(small.LastWindowCount, first - 20, first + 20);
    }

    [WindowsFact]
    public void Polling_is_cheap_and_allocation_free()
    {
        var detector = new WindowsHangDetector();
        var hung = new List<HungWindow>(16);
        detector.FindHungWindows(hung);

        const int calls = 500;
        var cpuBefore = SourceTestHelpers.CurrentThreadCpuTime();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < calls; i++)
        {
            detector.FindHungWindows(hung);
        }

        watch.Stop();
        var cpu = SourceTestHelpers.CurrentThreadCpuTime() - cpuBefore;
        var perCall = cpu.TotalMicroseconds / calls;
        var wallPerCall = watch.Elapsed.TotalMicroseconds / calls;
        output.WriteLine($"{detector.LastWindowCount} top-level windows, {perCall:F1} µs CPU per call " +
            $"({wallPerCall:F1} µs wall; the difference is time other threads had the core)");
        // The CPU share of one core at the interactive (1 s) and the background (5 s) poll interval of
        // IncidentRecorderOptions. CPU time, not wall time: a full test run keeps all cores busy, and waiting for a
        // core is not the detector's cost.
        output.WriteLine($"cost: {perCall / 1e6:P4} of one core at 1 s polling, {perCall / 5e6:P4} at 5 s");

        // Limited to this process (no hung window of its own): the enumeration itself allocates nothing.
        var own = new WindowsHangDetector(initialCapacity: 512, onlyProcessId: Environment.ProcessId);
        var ownHung = new List<HungWindow>(4);
        Assert.Equal(0, SourceTestHelpers.MeasureAllocations(() => own.FindHungWindows(ownHung), iterations: 200));

        // The whole desktop, with whatever is hung there: a window that stays hung keeps its record, so this is 0 as
        // well, unless another application hangs (a new record) or recovers during the measurement. Such a change is
        // real work, not a per-poll cost, so a few attempts are allowed; a steady per-poll allocation fails them all.
        var attempts = new List<long>();
        for (var attempt = 0; attempt < 5 && (attempts.Count == 0 || attempts[^1] != 0); attempt++)
        {
            attempts.Add(SourceTestHelpers.MeasureAllocations(() => detector.FindHungWindows(hung), iterations: 200));
        }

        output.WriteLine($"bytes allocated per 200 calls, by attempt: {string.Join(", ", attempts)}; " +
            $"{hung.Count} hung windows");
        Assert.Equal(0, attempts[^1]);

        // Target is well under 1 ms; the bound leaves room for a loaded test machine.
        Assert.True(perCall < 2_000, $"{perCall:F1} µs per call");
    }

    /// <summary>
    /// The detector must only ask the window manager (IsHungAppWindow and friends): a message sent to a hung window
    /// blocks the sender. GetWindowTextW sends WM_GETTEXT to windows of the own process, so it is banned too
    /// (InternalGetWindowText reads the stored text). The live test above hangs a window of this process, which would
    /// block on any such call; this guards the source as well.
    /// </summary>
    [Fact]
    public void Detector_source_never_sends_messages_to_windows()
    {
        var root = FindRepositoryRoot();
        if (root is null)
        {
            return;
        }

        var source = File.ReadAllText(Path.Combine(root, "src", "Helm.Platform.Windows", "Diagnosis",
            "WindowsHangDetector.cs"));
        string[] banned = ["SendMessage", "PostMessage", "SendNotifyMessage", "BroadcastSystemMessage"];
        foreach (var call in banned)
        {
            Assert.DoesNotContain(call, source, StringComparison.Ordinal);
        }

        // GetWindowText, GetWindowTextW, GetWindowTextLength; InternalGetWindowText is the allowed one.
        Assert.DoesNotMatch(@"(?<!Internal)GetWindowText", source);

        Assert.Contains("IsHungAppWindow(", source, StringComparison.Ordinal);
    }

    private static string? FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "HELM.slnx")))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
