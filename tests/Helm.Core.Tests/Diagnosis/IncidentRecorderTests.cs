using System.Diagnostics;
using System.Globalization;
using Helm.Core.Diagnosis;
using Helm.Core.History;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Core.Tests.Fakes;
using Xunit.Abstractions;

namespace Helm.Core.Tests.Diagnosis;

public sealed class IncidentRecorderTests(ITestOutputHelper output) : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly List<IDisposable> _owned = [];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "helm-incidents-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Marking_slow_lists_the_sensors_that_deviated_most_with_their_values()
    {
        var (sampler, provider, recorder) = Create();
        var raised = new List<Incident>();
        recorder.IncidentRecorded += raised.Add;

        // 20 s of normal values, then 10 s in which disk 4 is saturated and the CPU fell idle.
        Run(sampler, provider, 20, static (_, v) => { v[0] = 31; v[1] = 3; v[2] = 40; });
        Run(sampler, provider, 10, static (_, v) => { v[0] = 1; v[1] = 100; v[2] = 41; });

        var incident = recorder.MarkSlowNow();

        Assert.Equal(IncidentKind.UserMarked, incident.Kind);
        Assert.Equal(_time.GetUtcNow(), incident.Time);
        Assert.Equal(TimeSpan.Zero, incident.Duration);
        Assert.Equal("Disk 4 active time rose to 100.0 % (normal 3.0 %).", incident.Evidence[0]);
        Assert.Equal("CPU total fell to 1.0 % (normal 31.0 %).", incident.Evidence[1]);
        // 41 °C after 40 °C is within the temperature's normal spread.
        Assert.Equal(2, incident.Evidence.Count);
        Assert.Equal("You marked this moment as slow; disk 4 active time rose to 100.0 % (normal 3.0 %).",
            incident.Summary);
        Assert.Contains("Stack and wait analysis needs tracing, which is not available in this version.",
            incident.Limitations);
        Assert.Contains("Not elevated: other users' processes have no details.", incident.Limitations);
        Assert.Contains("Hung windows cannot be detected on this platform.", incident.Limitations);
        Assert.Same(incident, Assert.Single(recorder.Incidents));
        Assert.Same(incident, Assert.Single(raised));
    }

    [Fact]
    public void Evidence_is_capped_at_five_and_two_per_role()
    {
        var sensors = Enumerable.Range(0, 8)
            .Select(static i => TestSensors.Info("cpu", $"core/{i}", role: SensorRole.CpuCoreUtilization, name: $"Core {i}"))
            .Concat(Enumerable.Range(0, 5).Select(static i => TestSensors.Info("disk", $"d{i}", name: $"Busy {i}")))
            .ToArray();
        var (sampler, provider, recorder) = Create(sensors);

        Run(sampler, provider, 20, static (_, v) => v.AsSpan().Fill(5));
        // Cores rise more than the disks, but only two of them may be listed.
        Run(sampler, provider, 10, static (_, v) =>
        {
            v.AsSpan(0, 8).Fill(100);
            v.AsSpan(8).Fill(60);
        });

        var evidence = recorder.MarkSlowNow().Evidence;

        Assert.Equal(5, evidence.Count);
        Assert.Equal(2, evidence.Count(static e => e.StartsWith("CPU core", StringComparison.Ordinal)));
        Assert.Equal(3, evidence.Count(static e => e.StartsWith("Disk busy", StringComparison.Ordinal)));
    }

    [Fact]
    public void Too_little_data_is_stated_instead_of_guessing()
    {
        var (sampler, provider, recorder) = Create();
        Run(sampler, provider, 2, static (_, v) => v[1] = 50);

        var incident = recorder.MarkSlowNow();

        Assert.Empty(incident.Evidence);
        Assert.Equal("You marked this moment as slow.", incident.Summary);
        Assert.Contains("Too little data before this moment to compare sensors with their normal values.",
            incident.Limitations);
    }

    [Fact]
    public void Frames_older_than_the_window_are_not_used()
    {
        var (sampler, provider, recorder) = Create(window: TimeSpan.FromSeconds(10));
        // A spike long ago, then 12 s of flat values: nothing deviates in the last 10 s.
        Run(sampler, provider, 5, static (_, v) => v[1] = 100);
        Run(sampler, provider, 12, static (_, v) => v[1] = 3);

        Assert.Empty(recorder.MarkSlowNow().Evidence);
    }

    [Fact]
    public void Pressure_above_the_threshold_for_two_seconds_is_one_incident_per_episode()
    {
        var sensors = new[]
        {
            TestSensors.Info("memory", "pressure/some", SensorKind.Pressure, name: "Pressure (some)"),
            TestSensors.Info("memory", "pressure/full", SensorKind.Pressure, name: "Pressure (full)"),
        };
        var (sampler, provider, recorder) = Create(sensors);

        Run(sampler, provider, 10, static (_, v) => { v[0] = 3; v[1] = 1; });
        Run(sampler, provider, 2, static (_, v) => { v[0] = 34; v[1] = 30; });
        Assert.Empty(recorder.Incidents);

        // Third second above 20 %: held for 2 s.
        Run(sampler, provider, 5, static (_, v) => { v[0] = 34; v[1] = 30; });
        var incident = Assert.Single(recorder.Incidents);
        Assert.Equal(IncidentKind.Pressure, incident.Kind);
        Assert.Equal(TimeSpan.FromSeconds(2), incident.Duration);
        Assert.Equal(FakeTimeProvider.Epoch.AddSeconds(11), incident.Time);
        Assert.Equal("Tasks were stalled waiting for memory 34.0 % of the time, above 20 % for 2.0 s.", incident.Summary);
        Assert.Contains("Memory pressure (some) reached 34.0 % of the time.", incident.Evidence);
        Assert.Contains("Memory pressure (full) reached 30.0 % of the time.", incident.Evidence);

        // Below, then above again: a second episode.
        Run(sampler, provider, 1, static (_, v) => v[0] = 5);
        Run(sampler, provider, 3, static (_, v) => v[0] = 50);
        Assert.Equal(2, recorder.Incidents.Count);
    }

    [Fact]
    public void An_alert_start_is_an_incident_with_the_formatted_value()
    {
        var (sampler, provider, recorder) = Create();
        Run(sampler, provider, 5, static (_, v) => v[0] = 97);

        var incident = recorder.RecordAlert("CPU busy", new SensorId("cpu/utilization"), 96.4, _time.GetUtcNow());

        Assert.NotNull(incident);
        Assert.Equal(IncidentKind.Alert, incident.Kind);
        Assert.Equal("Alert \"CPU busy\" started: CPU total was 96.4 %.", incident.Summary);
        Assert.Equal("Alert \"x\" started: gone/sensor was 3.",
            recorder.RecordAlert("x", new SensorId("gone/sensor"), 3, _time.GetUtcNow())!.Summary);
    }

    [Fact]
    public void Top_processes_come_from_process_history_looking_a_little_back()
    {
        var history = new FakeProcessHistory { At = FakeTimeProvider.Epoch };
        var (sampler, provider, recorder) = Create(processHistory: history);
        Run(sampler, provider, 12, static (_, v) => v[0] = 10);

        var incident = recorder.MarkSlowNow();

        Assert.Equal("chrome", Assert.Single(incident.TopProcesses).Name);
        Assert.DoesNotContain(incident.Limitations, static l => l.Contains("process", StringComparison.OrdinalIgnoreCase) &&
            !l.Contains("other users", StringComparison.Ordinal));

        history.At = DateTimeOffset.MinValue;
        Assert.Contains("No process sample was recorded close to this moment.", recorder.MarkSlowNow().Limitations);
    }

    [Fact]
    public void A_window_hung_longer_than_the_threshold_becomes_one_incident_when_it_recovers()
    {
        var detector = new FakeHangDetector();
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);

        detector.Hung.Add(new HungWindow(42, "Explorer", "Downloads"));
        for (var i = 0; i < 5; i++)
        {
            recorder.PollHangs();
            _time.Advance(TimeSpan.FromMilliseconds(250));
        }

        Assert.Empty(recorder.Incidents);
        detector.Hung.Clear();
        recorder.PollHangs();

        // From the first to the last poll that saw it hung: a lower bound, and the sentence says so.
        var incident = Assert.Single(recorder.Incidents);
        Assert.Equal(IncidentKind.Hang, incident.Kind);
        Assert.Equal(TimeSpan.FromSeconds(1), incident.Duration);
        Assert.Equal(FakeTimeProvider.Epoch, incident.Time);
        Assert.Equal("Explorer (\"Downloads\") did not respond for at least 1.0 s.", incident.Summary);
        Assert.Equal("The window belongs to process 42; hung windows are checked every 1.0 s while HELM is open and " +
            "every 5.0 s in the background.", incident.Evidence[0]);
        Assert.StartsWith("The duration runs from the first to the last check", incident.Evidence[1], StringComparison.Ordinal);
    }

    [Fact]
    public void The_detection_delay_of_the_system_is_added_and_stated()
    {
        // Windows calls a window hung only after 5 s without an answer: it was hung that long before the first poll.
        var detector = new FakeHangDetector { Delay = TimeSpan.FromSeconds(5) };
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);

        detector.Hung.Add(new HungWindow(42, "Explorer", null));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromSeconds(1));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromSeconds(1));
        detector.Hung.Clear();
        recorder.PollHangs();

        var incident = Assert.Single(recorder.Incidents);
        Assert.Equal(TimeSpan.FromSeconds(6), incident.Duration);
        Assert.Equal(FakeTimeProvider.Epoch - TimeSpan.FromSeconds(5), incident.Time);
        Assert.Equal("Explorer did not respond for at least 6.0 s.", incident.Summary);
        Assert.Contains("only after it has not answered for 5.0 s; that delay is included", incident.Evidence[1],
            StringComparison.Ordinal);
    }

    [Fact]
    public void Hang_state_does_not_survive_switching_detection_off_and_on()
    {
        var detector = new FakeHangDetector();
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);
        detector.Hung.Add(new HungWindow(42, "Explorer", null));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromSeconds(2));
        recorder.PollHangs();

        // Tracing off for an hour, then on again: the window answers again by then.
        recorder.Configure(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), true);
        recorder.Configure(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), false);
        _time.Advance(TimeSpan.FromHours(1));
        detector.Hung.Clear();
        recorder.PollHangs();

        // Not "did not respond for 60 min 2 s": nobody watched during that hour.
        Assert.Empty(recorder.Incidents);
    }

    [Fact]
    public void A_gap_in_polling_forgets_windows_seen_before_it()
    {
        var detector = new FakeHangDetector();
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);
        detector.Hung.Add(new HungWindow(42, "Explorer", null));
        recorder.PollHangs();

        // The machine slept; the window is hung after waking too: no 30 min hang is invented.
        _time.Advance(TimeSpan.FromMinutes(30));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromSeconds(1));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromSeconds(1));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromSeconds(1));
        detector.Hung.Clear();
        recorder.PollHangs();

        var incident = Assert.Single(recorder.Incidents);
        Assert.Equal(TimeSpan.FromSeconds(2), incident.Duration);
    }

    [Fact]
    public void Hang_polling_is_slower_in_the_background()
    {
        var recorder = new IncidentRecorder(new IncidentRecorderOptions { HangDetector = new FakeHangDetector(), HangDetection = false });
        _owned.Add(recorder);

        Assert.Equal(TimeSpan.FromSeconds(1), recorder.HangPollInterval);
        recorder.SetInteractive(false);
        Assert.Equal(TimeSpan.FromSeconds(5), recorder.HangPollInterval);
        recorder.SetInteractive(true);
        Assert.Equal(TimeSpan.FromSeconds(1), recorder.HangPollInterval);
    }

    [Fact]
    public void Marks_have_their_own_quota_and_cannot_push_out_detected_incidents()
    {
        var recorder = new IncidentRecorder(new IncidentRecorderOptions { TimeProvider = _time, MaxIncidents = 10, MaxUserMarked = 3 });
        _owned.Add(recorder);
        recorder.RecordAlert("Hot", new SensorId("gpu/temp"), 95, _time.GetUtcNow());

        for (var i = 0; i < 50; i++)
        {
            _time.AdvanceSeconds(1);
            recorder.MarkSlowNow();
        }

        Assert.Equal(4, recorder.Incidents.Count);
        Assert.Equal(3, recorder.Incidents.Count(static i => i.Kind == IncidentKind.UserMarked));
        Assert.Equal(IncidentKind.Alert, recorder.Incidents[^1].Kind);
    }

    [Fact]
    public void Text_that_cannot_be_encoded_never_crashes_the_save()
    {
        // A lone surrogate (from a window title or a path) used to throw EncoderFallbackException on the thread pool.
        var path = Path.Combine(_directory, "incidents.bin");
        using (var recorder = new IncidentRecorder(new IncidentRecorderOptions { FilePath = path, TimeProvider = _time }))
        {
            recorder.RecordAlert("bad \uD800 rule " + new string('a', 380) + "\U0001F600", new SensorId("x/y"), 1,
                _time.GetUtcNow());
            Assert.True(SpinWait.SpinUntil(() => File.Exists(path), TimeSpan.FromSeconds(5)));
        }

        using var reopened = new IncidentRecorder(new IncidentRecorderOptions { FilePath = path, TimeProvider = _time });
        Assert.Null(reopened.Diagnostic);
        var incident = Assert.Single(reopened.Incidents);
        Assert.Contains("bad \uFFFD rule", incident.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_short_hang_is_not_an_incident()
    {
        var detector = new FakeHangDetector();
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);

        detector.Hung.Add(new HungWindow(42, "app", null));
        recorder.PollHangs();
        _time.Advance(TimeSpan.FromMilliseconds(250));
        detector.Hung.Clear();
        recorder.PollHangs();

        Assert.Empty(recorder.Incidents);
    }

    [Fact]
    public void A_window_still_hung_after_ten_seconds_is_reported_once()
    {
        var detector = new FakeHangDetector();
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);

        // Two windows of the same process are one hang.
        detector.Hung.Add(new HungWindow(7, "game", "Main"));
        detector.Hung.Add(new HungWindow(7, "game", "Tools"));
        for (var i = 0; i <= 44; i++)
        {
            recorder.PollHangs();
            _time.Advance(TimeSpan.FromMilliseconds(250));
        }

        var incident = Assert.Single(recorder.Incidents);
        Assert.Equal(TimeSpan.FromSeconds(10), incident.Duration);
        Assert.Equal("game (\"Main\") has not responded for at least 10.0 s and is still not responding.", incident.Summary);

        detector.Hung.Clear();
        recorder.PollHangs();
        Assert.Single(recorder.Incidents);
    }

    [Fact]
    public void A_failing_detector_is_reported_once_and_polling_continues()
    {
        var detector = new FakeHangDetector { Failure = new InvalidOperationException("no desktop") };
        var (_, _, recorder) = Create(detector: detector, hangDetection: false);

        recorder.PollHangs();
        recorder.PollHangs();

        Assert.Equal("Hang detection failed: no desktop", recorder.Diagnostic);
        detector.Failure = null;
        recorder.PollHangs();
        Assert.Equal(3, detector.Calls);
    }

    [Fact]
    public void The_polling_thread_runs_only_while_hang_detection_is_on()
    {
        var detector = new FakeHangDetector();
        var recorder = new IncidentRecorder(new IncidentRecorderOptions
        {
            HangDetector = detector,
            HangDetection = true,
            HangPollInterval = TimeSpan.FromMilliseconds(10),
        });

        Assert.True(recorder.IsWatchingHangs);
        Assert.True(SpinWait.SpinUntil(() => detector.Calls >= 3, TimeSpan.FromSeconds(5)));

        recorder.Configure(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), false);
        Assert.False(recorder.IsWatchingHangs);
        // Switching off does not wait for a poll in progress; it ends right after.
        Thread.Sleep(50);
        var calls = detector.Calls;
        Thread.Sleep(100);
        Assert.Equal(calls, detector.Calls);

        recorder.Configure(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500), true);
        Assert.True(recorder.IsWatchingHangs);
        recorder.Dispose();
        Assert.False(recorder.IsWatchingHangs);
        calls = detector.Calls;
        Thread.Sleep(100);
        Assert.Equal(calls, detector.Calls);

        using var withoutDetector = new IncidentRecorder(new IncidentRecorderOptions { HangDetection = true });
        Assert.False(withoutDetector.IsWatchingHangs);
    }

    [Fact]
    public void Switching_hang_detection_off_does_not_wait_for_a_handler_that_needs_the_callers_lock()
    {
        // LocalSession applies settings under its lock; a handler of IncidentRecorded may need that lock.
        var detector = new FakeHangDetector();
        detector.Hung.Add(new HungWindow(1, "app", null));
        var recorder = new IncidentRecorder(new IncidentRecorderOptions
        {
            HangDetector = detector,
            HangDetection = false,
            HangPollInterval = TimeSpan.FromMilliseconds(10),
            HangReportAfter = TimeSpan.Zero,
        });
        _owned.Add(recorder);
        var callerLock = new object();
        using var inHandler = new ManualResetEventSlim();
        recorder.IncidentRecorded += _ =>
        {
            inHandler.Set();
            lock (callerLock)
            {
            }
        };

        // Enable hang detection only after the handler is attached so the polling thread cannot record and finish
        // the incident before we subscribe.
        recorder.Configure(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500),
            hangDetection: true);

        using var configured = new ManualResetEventSlim();
        lock (callerLock)
        {
            Assert.True(inHandler.Wait(TimeSpan.FromSeconds(5)), "the handler to run on the polling thread");
            var settings = new Thread(() =>
            {
                recorder.Configure(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500),
                    hangDetection: false);
                configured.Set();
            }) { IsBackground = true };
            settings.Start();
            Assert.True(configured.Wait(TimeSpan.FromSeconds(5)), "Configure returned while the handler waits");
        }

        Assert.False(recorder.IsWatchingHangs);
    }

    [Fact]
    public void Incidents_survive_a_restart_and_only_the_newest_are_kept()
    {
        var path = Path.Combine(_directory, "incidents.bin");
        using (var recorder = new IncidentRecorder(new IncidentRecorderOptions { FilePath = path, MaxIncidents = 3, TimeProvider = _time }))
        {
            for (var i = 0; i < 5; i++)
            {
                _time.AdvanceSeconds(1);
                recorder.MarkSlowNow();
            }
        }

        using var reopened = new IncidentRecorder(new IncidentRecorderOptions { FilePath = path, MaxIncidents = 3, TimeProvider = _time });

        Assert.Null(reopened.Diagnostic);
        Assert.Equal([5, 4, 3], reopened.Incidents.Select(static i => (int)(i.Time - FakeTimeProvider.Epoch).TotalSeconds));
        Assert.True(reopened.FileBytes > 0);
    }

    [Fact]
    public void A_damaged_file_is_reported_and_replaced()
    {
        var path = Path.Combine(_directory, "incidents.bin");
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(path, "HELMINCD\u0001\0\0\0\u0005\0\0\0garbage"u8.ToArray());

        using (var recorder = new IncidentRecorder(new IncidentRecorderOptions { FilePath = path, TimeProvider = _time }))
        {
            Assert.Empty(recorder.Incidents);
            Assert.Contains("was not used", recorder.Diagnostic, StringComparison.Ordinal);
            recorder.MarkSlowNow();
        }

        using var reopened = new IncidentRecorder(new IncidentRecorderOptions { FilePath = path, TimeProvider = _time });
        Assert.Null(reopened.Diagnostic);
        Assert.Single(reopened.Incidents);
    }

    [Fact]
    public void A_tick_with_300_sensors_and_a_30_second_window_allocates_nothing()
    {
        const int Sensors = 300;
        var sensors = Enumerable.Range(0, Sensors)
            .Select(static i => TestSensors.Info($"dev{i / 10}", $"s{i % 10}", (SensorKind)(i % 16), name: $"Sensor {i}"))
            .ToArray();
        var provider = new FakeProvider("big", sensors) { RecordContexts = false };
        provider.Components.AddRange(Enumerable.Range(0, 30)
            .Select(static i => new ComponentInfo(new ComponentId($"dev{i}"), ComponentKind.Other, $"Device {i}")));
        provider.Values.AsSpan().Fill(10);
        var sampler = new SensorSampler([provider], null, _time);
        _owned.Add(sampler);
        var recorder = new IncidentRecorder(new IncidentRecorderOptions
        {
            Window = TimeSpan.FromSeconds(30),
            ExpectedInterval = TimeSpan.FromSeconds(1),
            TimeProvider = _time,
        });
        _owned.Add(recorder);
        var timed = new TimedSink(recorder);
        sampler.AddSink(timed);

        for (var i = 0; i < 100; i++)
        {
            _time.AdvanceSeconds(1);
            sampler.SampleOnce();
        }

        timed.Reset();
        const int Ticks = 1000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Ticks; i++)
        {
            _time.AdvanceSeconds(1);
            provider.Values[i % Sensors] = i;
            sampler.SampleOnce();
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var perTick = timed.Elapsed / Ticks;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"IncidentRecorder.OnSample, {Sensors} sensors, 31-frame ring: {perTick.TotalMicroseconds:F2} µs per tick, {allocated} bytes over {Ticks} ticks"));
        Assert.Equal(0, allocated);
        Assert.Equal(Sensors, sampler.Catalog.Sensors.Count);

        // Analysis of a full window is fast enough to run on the sampling thread when a trigger fires.
        var watch = Stopwatch.StartNew();
        var incident = recorder.MarkSlowNow();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"MarkSlowNow over 31 frames × {Sensors} sensors: {watch.Elapsed.TotalMilliseconds:F2} ms, {incident.Evidence.Count} evidence lines"));
    }

    private (SensorSampler Sampler, FakeProvider Provider, IncidentRecorder Recorder) Create(
        SensorInfo[]? sensors = null, TimeSpan? window = null, IProcessHistory? processHistory = null,
        IHangDetector? detector = null, bool hangDetection = true)
    {
        sensors ??=
        [
            TestSensors.Info("cpu", "utilization", name: "Total"),
            TestSensors.Info("storage/disk4", "active", name: "Active time"),
            TestSensors.Info("gpu", "temp", SensorKind.Temperature, name: "Temperature"),
        ];
        var provider = new FakeProvider("test", sensors) { RecordContexts = false };
        foreach (var component in sensors.Select(static s => s.Component).Distinct())
        {
            var name = component.Value switch
            {
                "cpu" => "CPU",
                "storage/disk4" => "Disk 4",
                "gpu" => "GPU",
                "memory" => "Memory",
                "disk" => "Disk",
                _ => component.Value,
            };
            provider.Components.Add(new ComponentInfo(component, ComponentKind.Other, name));
        }

        var sampler = new SensorSampler([provider], null, _time);
        _owned.Add(sampler);
        var recorder = new IncidentRecorder(new IncidentRecorderOptions
        {
            Window = window ?? TimeSpan.FromSeconds(30),
            TimeProvider = _time,
            ProcessHistory = processHistory,
            HangDetector = detector,
            HangDetection = hangDetection,
        });
        _owned.Add(recorder);
        sampler.AddSink(recorder);
        return (sampler, provider, recorder);
    }

    /// <summary>One tick per second: sets values, advances the clock, samples.</summary>
    private void Run(SensorSampler sampler, FakeProvider provider, int seconds, Action<int, double[]> values)
    {
        for (var i = 0; i < seconds; i++)
        {
            values(i, provider.Values);
            _time.AdvanceSeconds(1);
            sampler.SampleOnce();
        }
    }

    private sealed class TimedSink(ISampleSink inner) : ISampleSink
    {
        private long _ticks;

        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(0, _ticks);

        public void Reset() => _ticks = 0;

        public void OnSample(in SampleFrame frame)
        {
            var start = Stopwatch.GetTimestamp();
            inner.OnSample(frame);
            _ticks += Stopwatch.GetTimestamp() - start;
        }
    }

    private sealed class FakeHangDetector : IHangDetector
    {
        public List<HungWindow> Hung { get; } = [];

        public Exception? Failure { get; set; }

        public TimeSpan Delay { get; set; }

        public TimeSpan DetectionDelay => Delay;

        public int Calls => Volatile.Read(ref _calls);

        private int _calls;

        public void FindHungWindows(List<HungWindow> hung)
        {
            Interlocked.Increment(ref _calls);
            if (Failure is not null)
            {
                throw Failure;
            }

            hung.Clear();
            hung.AddRange(Hung);
        }
    }

    private sealed class FakeProcessHistory : IProcessHistory
    {
        /// <summary>The only moment (10 s bucket) with a process sample.</summary>
        public DateTimeOffset At { get; set; }

        public IReadOnlyList<ProcessHistoryEntry> GetTop(DateTimeOffset moment, int count) =>
            Math.Abs((moment - At).TotalSeconds) < 10 ? [new ProcessHistoryEntry("C:/chrome.exe", "chrome", 12.5, 1e9)] : [];

        public int Read(string groupKey, ProcessMetric metric, DateTimeOffset oldest, DateTimeOffset newest,
            TimeSpan resolution, Span<HistoryPoint> destination) => 0;
    }
}
