using Helm.Core.Processes;
using Helm.Core.Sensors;

namespace Helm.Core.Diagnosis;

/// <summary>
/// Stall diagnosis v1 (spec section 12): keeps the last <see cref="IncidentRecorderOptions.Window"/> of sampled values
/// and turns triggers into <see cref="Incident"/>s with evidence. Triggers: the user ("that was slow just now",
/// <see cref="MarkSlowNow"/>), a window that does not answer (polled from an <see cref="IHangDetector"/> on its own
/// thread), stall pressure above its threshold for a while (sensors of kind <see cref="SensorKind.Pressure"/>, Linux
/// PSI "some"), and an alert that starts (<see cref="RecordAlert"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Cost.</b> <see cref="OnSample"/> runs on the sampling thread: it copies the frame's values into a preallocated
/// ring (one uncontended lock) and checks the pressure sensors. It allocates nothing, except once when the catalog
/// changes. Analysis and allocation happen only when a trigger fires.
/// </para>
/// <para>
/// <b>Hang polling</b> runs on a dedicated background thread every <see cref="IncidentRecorderOptions.HangPollInterval"/>
/// while a HELM window is visible and every <see cref="IncidentRecorderOptions.BackgroundHangPollInterval"/> otherwise
/// (<see cref="SetInteractive"/>), only while hang detection is on and a detector exists; it stops when switched off
/// or disposed. Hang durations are lower bounds: from the first to the last poll that saw the window hung, plus the
/// detector's <see cref="IHangDetector.DetectionDelay"/>.
/// </para>
/// <para>
/// <b>Persistence.</b> The newest <see cref="IncidentRecorderOptions.MaxIncidents"/> incidents are kept in memory and,
/// with a file path, in a small binary file (<see cref="IncidentFile"/>) that is rewritten on a thread-pool thread
/// after each new incident and loaded at start.
/// </para>
/// <para>
/// Thread-safe. <see cref="IncidentRecorded"/> is raised on the thread that recorded the incident (sampling thread,
/// hang thread, or the caller of <see cref="MarkSlowNow"/>), after <see cref="Incidents"/> contains it.
/// </para>
/// </remarks>
public sealed class IncidentRecorder : ISampleSink, IDisposable
{
    /// <summary>Most frames the ring keeps, whatever the window and interval.</summary>
    public const int MaxFrames = 4096;

    private static readonly TimeSpan[] ProcessLookBack = [TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private readonly TimeProvider _time;
    private readonly IProcessHistory? _processHistory;
    private readonly IHangDetector? _hangDetector;
    private readonly string? _filePath;
    private readonly long _maxFileBytes;
    private readonly int _maxIncidents;
    private readonly bool _isElevated;
    private readonly double _pressureThreshold;
    private readonly TimeSpan _pressureDuration;
    private readonly TimeSpan _hangPollInterval;
    private readonly TimeSpan _backgroundHangPollInterval;
    private readonly TimeSpan _hangReportAfter;
    private readonly int _maxUserMarked;

    // Ring of frame values. Guarded by _ringLock; written by the sampling thread, copied by triggers.
    private readonly Lock _ringLock = new();
    private SensorCatalog? _ringCatalog;
    private double[] _ringValues = [];
    private long[] _ringTimes = [];
    private int _ringSlots;
    private int _ringSensors;
    private int _ringNext;
    private int _ringCount;
    private int _pendingSlots;

    // Pressure state. Sampling thread only.
    private SensorCatalog? _pressureCatalog;
    private PressureState[] _pressure = [];

    // Incidents. Guarded by _incidentsLock.
    private readonly Lock _incidentsLock = new();
    private readonly List<Incident> _incidents = [];
    private Incident[] _snapshot = [];
    private int _changes;
    private int _saveScheduled;
    private readonly Lock _fileLock = new();
    private int _savedChanges;
    private string? _diagnostic;

    // Hang detection. Guarded by _hangLock; _hangs and _hung belong to the polling thread.
    private readonly Lock _hangLock = new();
    private readonly Lock _pollLock = new();
    private readonly Dictionary<int, HangState> _hangs = [];
    private readonly List<HungWindow> _hung = [];
    private readonly List<int> _recovered = [];
    private HangLoop? _hangLoop;
    private bool _hangDetection;
    private long _hangThresholdTicks;
    private bool _hangFailed;
    private bool _interactive;
    private int _hangEpoch;
    private int _polledEpoch;
    private long _lastPoll;

    private int _disposed;

    public IncidentRecorder(IncidentRecorderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxIncidents, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.HangPollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.BackgroundHangPollInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxUserMarked, 1);
        _time = options.TimeProvider ?? TimeProvider.System;
        _processHistory = options.ProcessHistory;
        _hangDetector = options.HangDetector;
        _filePath = options.FilePath is null ? null : Path.GetFullPath(options.FilePath);
        _maxFileBytes = options.MaxFileBytes;
        _maxIncidents = options.MaxIncidents;
        _isElevated = options.IsElevated;
        _pressureThreshold = options.PressureThresholdPercent;
        _pressureDuration = options.PressureDuration;
        _hangPollInterval = options.HangPollInterval;
        _backgroundHangPollInterval = options.BackgroundHangPollInterval;
        _hangReportAfter = options.HangReportAfter;
        _maxUserMarked = options.MaxUserMarked;
        _interactive = options.Interactive;
        Window = options.Window;
        Load();
        Configure(options.Window, options.ExpectedInterval, options.HangThreshold, options.HangDetection);
    }

    /// <summary>How far back an incident looks.</summary>
    public TimeSpan Window { get; private set; }

    /// <summary>Recorded incidents, newest first.</summary>
    public IReadOnlyList<Incident> Incidents => Volatile.Read(ref _snapshot);

    /// <summary>Raised when an incident was recorded (see the class remarks for the thread).</summary>
    public event Action<Incident>? IncidentRecorded;

    /// <summary>A problem with the incident file or the hang detector, or null.</summary>
    public string? Diagnostic => Volatile.Read(ref _diagnostic);

    /// <summary>Size of the incident file on disk (0 without a file).</summary>
    public long FileBytes
    {
        get
        {
            try
            {
                return _filePath is not null && File.Exists(_filePath) ? new FileInfo(_filePath).Length : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }
    }

    /// <summary>Whether the hang polling thread runs (tests, diagnostics).</summary>
    public bool IsWatchingHangs
    {
        get
        {
            lock (_hangLock)
            {
                return _hangLoop is not null;
            }
        }
    }

    /// <summary>The current hang polling interval: interactive or background.</summary>
    public TimeSpan HangPollInterval => Volatile.Read(ref _interactive) ? _hangPollInterval : _backgroundHangPollInterval;

    /// <summary>
    /// A HELM window became visible (<see cref="IncidentRecorderOptions.HangPollInterval"/>) or hidden
    /// (<see cref="IncidentRecorderOptions.BackgroundHangPollInterval"/>). Takes effect after the current wait.
    /// </summary>
    public void SetInteractive(bool interactive)
    {
        HangLoop? loop;
        lock (_hangLock)
        {
            if (_interactive == interactive)
            {
                return;
            }

            Volatile.Write(ref _interactive, interactive);
            loop = _hangLoop;
        }

        // A switch to the faster interval should not wait out a background interval.
        loop?.Wake();
    }

    /// <summary>
    /// Applies new diagnosis settings: the window (the ring is resized at the next tick and starts empty), the hang
    /// threshold, and whether hung windows are watched (starts or stops the polling thread).
    /// </summary>
    public void Configure(TimeSpan window, TimeSpan expectedInterval, TimeSpan hangThreshold, bool hangDetection)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        var slots = SlotsFor(window, expectedInterval);
        lock (_ringLock)
        {
            Window = window;
            // Same size: keep the frames (settings change often for unrelated reasons).
            _pendingSlots = slots != _ringSlots ? slots : 0;
        }

        HangLoop? stop = null;
        lock (_hangLock)
        {
            Volatile.Write(ref _hangThresholdTicks, hangThreshold.Ticks);
            _hangDetection = hangDetection;
            var run = hangDetection && _hangDetector is not null && Volatile.Read(ref _disposed) == 0;
            if (run && _hangLoop is null)
            {
                // Windows seen before detection was switched off are history: the next poll starts over.
                Interlocked.Increment(ref _hangEpoch);
                _hangLoop = HangLoop.Start(this);
            }
            else if (!run && _hangLoop is not null)
            {
                Interlocked.Increment(ref _hangEpoch);
                stop = _hangLoop;
                _hangLoop = null;
            }
        }

        // Not waited for: Configure may run under a caller's lock that an IncidentRecorded handler on the polling
        // thread needs. A poll still running finishes on its own; polls are serialized, so a new thread cannot overlap.
        stop?.Stop(wait: false);
    }

    /// <summary>Copies the frame into the ring and checks pressure. Sampling thread only; allocation-free.</summary>
    public void OnSample(in SampleFrame frame)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var values = frame.Values;
        lock (_ringLock)
        {
            if (!ReferenceEquals(frame.Catalog, _ringCatalog) || _pendingSlots != 0)
            {
                Resize(frame.Catalog, values.Length);
            }

            values.CopyTo(_ringValues.AsSpan(_ringNext * _ringSensors, _ringSensors));
            _ringTimes[_ringNext] = frame.Time.UtcTicks;
            _ringNext = (_ringNext + 1) % _ringSlots;
            _ringCount = Math.Min(_ringCount + 1, _ringSlots);
        }

        CheckPressure(frame);
    }

    /// <summary>"That was slow just now": records an incident from the window up to now.</summary>
    public Incident MarkSlowNow()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var now = _time.GetUtcNow();
        var window = CopyWindow(now);
        var top = Deviations(window, out var evidence);
        var summary = top is null
            ? "You marked this moment as slow."
            : $"You marked this moment as slow; {LowerFirst(top)}";
        var processes = TopProcesses(now);
        return Record(new Incident(Guid.NewGuid(), now, IncidentKind.UserMarked, TimeSpan.Zero, summary, evidence,
            Limitations(window, processes), processes));
    }

    /// <summary>
    /// An alert started: records an incident with the window before it. <paramref name="sensor"/> is formatted with
    /// its unit when the current catalog knows it.
    /// </summary>
    public Incident? RecordAlert(string ruleName, SensorId sensor, double value, DateTimeOffset started)
    {
        ArgumentNullException.ThrowIfNull(ruleName);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var window = CopyWindow(started);
        Deviations(window, out var evidence);
        string reading;
        if (window.Catalog.TryGetSensor(sensor, out var descriptor))
        {
            reading = $"{IncidentEvidence.Subject(window.Catalog, descriptor)} was " +
                SensorFormatter.Format(new SensorValue(value), descriptor);
        }
        else
        {
            reading = $"{sensor.Value} was {SensorFormatter.Format(new SensorValue(value), SensorUnit.Count)}";
        }

        var processes = TopProcesses(started);
        return Record(new Incident(Guid.NewGuid(), started, IncidentKind.Alert, TimeSpan.Zero,
            $"Alert \"{ruleName}\" started: {reading}.", evidence, Limitations(window, processes), processes));
    }

    /// <summary>
    /// One poll of the hang detector: windows seen hung are tracked by process; one that recovers after at least the
    /// threshold, or is still hung after <see cref="IncidentRecorderOptions.HangReportAfter"/>, becomes one incident.
    /// Called by the polling thread; internal for tests.
    /// </summary>
    internal void PollHangs()
    {
        if (_hangDetector is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_pollLock)
        {
            PollHangsLocked(_hangDetector);
        }
    }

    private void PollHangsLocked(IHangDetector detector)
    {
        var now = _time.GetTimestamp();
        // A gap in polling (detection was off, the machine slept, the thread starved) breaks the chain of
        // observations: a window seen before it is not known to have been hung all along, so it is forgotten unreported.
        var epoch = Volatile.Read(ref _hangEpoch);
        var maxGap = (_backgroundHangPollInterval * 2) + TimeSpan.FromSeconds(1);
        if (epoch != _polledEpoch || (_lastPoll != 0 && _time.GetElapsedTime(_lastPoll, now) > maxGap))
        {
            _hangs.Clear();
            _polledEpoch = epoch;
        }

        _lastPoll = now;
        _hung.Clear();
        try
        {
            detector.FindHungWindows(_hung);
        }
#pragma warning disable CA1031 // A failing platform call must not end the polling thread; it is reported once.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!_hangFailed)
            {
                _hangFailed = true;
                Volatile.Write(ref _diagnostic, "Hang detection failed: " + ex.Message);
            }

            return;
        }

        foreach (var window in _hung)
        {
            if (!_hangs.TryGetValue(window.ProcessId, out var state))
            {
                state = new HangState(window, now, _time.GetUtcNow());
                _hangs.Add(window.ProcessId, state);
            }

            state.LastSeen = now;
            var hungFor = HungFor(detector, state);
            if (!state.Reported && hungFor >= _hangReportAfter)
            {
                state.Reported = true;
                RecordHang(state, hungFor, stillHung: true);
            }
        }

        _recovered.Clear();
        foreach (var (processId, state) in _hangs)
        {
            if (state.LastSeen != now)
            {
                _recovered.Add(processId);
            }
        }

        foreach (var processId in _recovered)
        {
            var state = _hangs[processId];
            _hangs.Remove(processId);
            var hungFor = HungFor(detector, state);
            if (!state.Reported && hungFor.Ticks >= Volatile.Read(ref _hangThresholdTicks))
            {
                RecordHang(state, hungFor, stillHung: false);
            }
        }
    }

    /// <summary>
    /// A lower bound of how long the window did not answer: from the first to the last poll that saw it hung (it may
    /// have recovered at any moment up to the next poll), plus the time the OS waits before it calls a window hung.
    /// </summary>
    private TimeSpan HungFor(IHangDetector detector, HangState state) =>
        _time.GetElapsedTime(state.FirstSeen, state.LastSeen) + DetectionDelay(detector);

    private static TimeSpan DetectionDelay(IHangDetector detector)
    {
        var delay = detector.DetectionDelay;
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    /// <summary>Stops hang polling and writes the incident file if it changed.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        HangLoop? loop;
        lock (_hangLock)
        {
            loop = _hangLoop;
            _hangLoop = null;
        }

        loop?.Stop(wait: true);
        Save();
    }

    // ---- Ring --------------------------------------------------------------------------------------------------

    private static int SlotsFor(TimeSpan window, TimeSpan expectedInterval)
    {
        var interval = expectedInterval > TimeSpan.Zero ? expectedInterval : TimeSpan.FromSeconds(1);
        var frames = Math.Ceiling(window / interval) + 1;
        return (int)Math.Clamp(frames, 4, MaxFrames);
    }

    /// <summary>Caller holds the ring lock. Allocates: only on a catalog or window change.</summary>
    private void Resize(SensorCatalog catalog, int sensors)
    {
        var slots = _pendingSlots != 0 ? _pendingSlots : _ringSlots;
        _pendingSlots = 0;
        if (slots != _ringSlots || sensors != _ringSensors)
        {
            _ringValues = new double[slots * Math.Max(1, sensors)];
            _ringTimes = new long[slots];
        }

        _ringCatalog = catalog;
        _ringSlots = slots;
        _ringSensors = sensors;
        // Old frames belong to another catalog or window: start over.
        _ringNext = 0;
        _ringCount = 0;
    }

    /// <summary>The frames up to <paramref name="until"/> and no older than the window before it, oldest first.</summary>
    private IncidentWindow CopyWindow(DateTimeOffset until)
    {
        lock (_ringLock)
        {
            if (_ringCatalog is null || _ringCount == 0)
            {
                return IncidentWindow.Empty;
            }

            var newest = until.UtcTicks;
            var oldest = newest - Window.Ticks;
            var start = (_ringNext - _ringCount + _ringSlots) % _ringSlots;
            var picked = new List<int>(_ringCount);
            for (var i = 0; i < _ringCount; i++)
            {
                var slot = (start + i) % _ringSlots;
                var time = _ringTimes[slot];
                if (time >= oldest && time <= newest)
                {
                    picked.Add(slot);
                }
            }

            var values = new double[picked.Count * _ringSensors];
            var times = new long[picked.Count];
            for (var i = 0; i < picked.Count; i++)
            {
                Array.Copy(_ringValues, picked[i] * _ringSensors, values, i * _ringSensors, _ringSensors);
                times[i] = _ringTimes[picked[i]];
            }

            return new IncidentWindow(_ringCatalog, values, times, picked.Count, _ringSensors);
        }
    }

    // ---- Pressure ----------------------------------------------------------------------------------------------

    private void CheckPressure(in SampleFrame frame)
    {
        if (!ReferenceEquals(frame.Catalog, _pressureCatalog))
        {
            _pressureCatalog = frame.Catalog;
            var states = new List<PressureState>();
            foreach (var sensor in frame.Catalog.Sensors)
            {
                if (sensor.Kind == SensorKind.Pressure && sensor.Id.Value.EndsWith("/some", StringComparison.Ordinal))
                {
                    states.Add(new PressureState { Index = sensor.Index });
                }
            }

            _pressure = [.. states];
        }

        for (var i = 0; i < _pressure.Length; i++)
        {
            ref var state = ref _pressure[i];
            var value = state.Index < frame.Values.Length ? frame.Values[state.Index] : double.NaN;
            if (!(value > _pressureThreshold))
            {
                state.Above = false;
                state.Reported = false;
                continue;
            }

            if (!state.Above)
            {
                state.Above = true;
                state.Since = frame.Timestamp;
                state.SinceTime = frame.Time;
            }

            var held = _time.GetElapsedTime(state.Since, frame.Timestamp);
            if (!state.Reported && held >= _pressureDuration)
            {
                state.Reported = true;
                RecordPressure(frame.Catalog.Sensors[state.Index], value, state.SinceTime, frame.Time, held);
            }
        }
    }

    private void RecordPressure(SensorDescriptor sensor, double value, DateTimeOffset since, DateTimeOffset now,
        TimeSpan held)
    {
        var window = CopyWindow(now);
        Deviations(window, out var evidence);
        evidence.InsertRange(0, IncidentEvidence.Pressure(window, always: true));
        // Linux PSI: cpu, memory and io pressure sit on the CPU, memory and storage components.
        var resource = sensor.Component == ComponentIds.Cpu ? "CPU time"
            : sensor.Component == ComponentIds.Memory ? "memory"
            : sensor.Component == ComponentIds.Storage ? "I/O"
            : IncidentEvidence.Subject(_pressureCatalog ?? SensorCatalog.Empty, sensor);
        var summary = $"Tasks were stalled waiting for {resource} " +
            $"{SensorFormatter.Format(new SensorValue(value), sensor)} of the time, above " +
            $"{_pressureThreshold.ToString("0", CultureInfo.InvariantCulture)} % for " +
            $"{SensorFormatter.FormatDuration(held)}.";
        var processes = TopProcesses(now);
        Record(new Incident(Guid.NewGuid(), since, IncidentKind.Pressure, held, summary, evidence,
            Limitations(window, processes), processes));
    }

    // ---- Hangs -------------------------------------------------------------------------------------------------

    private void RecordHang(HangState state, TimeSpan hungFor, bool stillHung)
    {
        var now = _time.GetUtcNow();
        var window = CopyWindow(now);
        Deviations(window, out var evidence);
        var name = state.Window.ProcessName.Length > 0 ? state.Window.ProcessName
            : string.Create(CultureInfo.InvariantCulture, $"Process {state.Window.ProcessId}");
        var title = string.IsNullOrWhiteSpace(state.Window.WindowTitle) ? "" : $" (\"{state.Window.WindowTitle}\")";
        var duration = SensorFormatter.FormatDuration(hungFor);
        var summary = stillHung
            ? $"{name}{title} has not responded for at least {duration} and is still not responding."
            : $"{name}{title} did not respond for at least {duration}.";
        var delay = _hangDetector is null ? TimeSpan.Zero : DetectionDelay(_hangDetector);
        evidence.Insert(0, $"The window belongs to process {state.Window.ProcessId.ToString(CultureInfo.InvariantCulture)}; " +
            $"hung windows are checked every {SensorFormatter.FormatDuration(_hangPollInterval)} while HELM is open " +
            $"and every {SensorFormatter.FormatDuration(_backgroundHangPollInterval)} in the background.");
        evidence.Insert(1, delay > TimeSpan.Zero
            ? "The system reports a window as not responding only after it has not answered for " +
              $"{SensorFormatter.FormatDuration(delay)}; that delay is included, and the hang may have lasted up to " +
              "one check longer."
            : "The duration runs from the first to the last check that saw the window hung; the hang may have " +
              "lasted up to one check longer.");
        var processes = TopProcesses(now);
        Record(new Incident(Guid.NewGuid(), state.FirstSeenTime - delay, IncidentKind.Hang, hungFor, summary, evidence,
            Limitations(window, processes), processes));
    }

    // ---- Evidence ----------------------------------------------------------------------------------------------

    /// <summary>Deviating sensors plus notable pressure; returns the strongest deviation's sentence, or null.</summary>
    private static string? Deviations(IncidentWindow window, out List<string> evidence)
    {
        evidence = IncidentEvidence.Deviations(window);
        var top = evidence.Count > 0 ? evidence[0] : null;
        evidence.AddRange(IncidentEvidence.Pressure(window, always: false));
        return top;
    }

    private List<string> Limitations(IncidentWindow window, IReadOnlyList<ProcessHistoryEntry> top)
    {
        var limitations = new List<string>
        {
            "Stack and wait analysis needs tracing, which is not available in this version.",
        };

        if (!_isElevated)
        {
            limitations.Add("Not elevated: other users' processes have no details.");
        }

        if (_hangDetector is null)
        {
            limitations.Add("Hung windows cannot be detected on this platform.");
        }
        else if (!Volatile.Read(ref _hangDetection))
        {
            limitations.Add("Hung windows are not watched because diagnosis tracing is off.");
        }

        if (window.Frames < 4)
        {
            limitations.Add("Too little data before this moment to compare sensors with their normal values.");
        }
        else if (window.Span < Window / 2)
        {
            limitations.Add($"Only {SensorFormatter.FormatDuration(window.Span)} of data before this moment were " +
                "available.");
        }

        if (_processHistory is null)
        {
            limitations.Add("Per-process history is off, so the busiest applications are not known.");
        }
        else if (top.Count == 0)
        {
            limitations.Add("No process sample was recorded close to this moment.");
        }

        return limitations;
    }

    private IReadOnlyList<ProcessHistoryEntry> TopProcesses(DateTimeOffset at)
    {
        if (_processHistory is null)
        {
            return [];
        }

        // Processes are sampled less often than sensors: look a little back when the newest bucket is still empty.
        foreach (var back in ProcessLookBack)
        {
            var top = _processHistory.GetTop(at - back, 5);
            if (top.Count > 0)
            {
                return top;
            }
        }

        return [];
    }

    private static string LowerFirst(string text) =>
        text.Length > 1 && char.IsUpper(text[0]) && char.IsLower(text[1])
            ? char.ToLowerInvariant(text[0]) + text[1..]
            : text;

    // ---- Incidents and file ------------------------------------------------------------------------------------

    private Incident Record(Incident incident)
    {
        incident = IncidentFile.Clamp(incident);
        lock (_incidentsLock)
        {
            _incidents.Insert(0, incident);
            if (incident.Kind == IncidentKind.UserMarked)
            {
                // Marks have their own quota, so pressing "that was slow" again and again cannot push out the
                // detected incidents.
                var marks = 0;
                for (var i = 0; i < _incidents.Count; i++)
                {
                    if (_incidents[i].Kind == IncidentKind.UserMarked && ++marks > _maxUserMarked)
                    {
                        _incidents.RemoveAt(i--);
                    }
                }
            }

            if (_incidents.Count > _maxIncidents)
            {
                _incidents.RemoveRange(_maxIncidents, _incidents.Count - _maxIncidents);
            }

            Volatile.Write(ref _snapshot, [.. _incidents]);
            _changes++;
        }

        ScheduleSave();
        var handlers = IncidentRecorded;
        if (handlers is not null)
        {
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<Incident>)handler)(incident);
                }
#pragma warning disable CA1031 // A failing listener must not stop the recorder or hide the incident from others.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }

        return incident;
    }

    private void ScheduleSave()
    {
        if (_filePath is null || Interlocked.Exchange(ref _saveScheduled, 1) != 0)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(static recorder =>
        {
            Volatile.Write(ref recorder._saveScheduled, 0);
            if (Volatile.Read(ref recorder._disposed) == 0)
            {
                // After disposal, Dispose has written the final state itself. Save never throws: an exception here
                // would end the process.
                recorder.Save();
            }
        }, this, preferLocal: false);
    }

    /// <summary>Writes the file when something changed since the last write. Any thread; serialized.</summary>
    private void Save()
    {
        if (_filePath is null)
        {
            return;
        }

        lock (_fileLock)
        {
            Incident[] incidents;
            int changes;
            lock (_incidentsLock)
            {
                changes = _changes;
                incidents = _snapshot;
            }

            if (changes == _savedChanges)
            {
                return;
            }

            try
            {
                IncidentFile.Save(_filePath, incidents, _maxFileBytes);
                _savedChanges = changes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _diagnostic, $"Incidents cannot be saved to {_filePath}: {ex.Message}");
            }
#pragma warning disable CA1031 // Runs on a thread-pool thread and in Dispose: any failure must become a diagnostic, never end the process or skip the caller's shutdown.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // Remembered as saved: the same incidents would fail the same way at every later save.
                _savedChanges = changes;
                Volatile.Write(ref _diagnostic,
                    $"Incidents cannot be saved to {_filePath}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void Load()
    {
        if (_filePath is null)
        {
            return;
        }

        try
        {
            var loaded = IncidentFile.Load(_filePath, _maxFileBytes);
            lock (_incidentsLock)
            {
                _incidents.AddRange(loaded.Take(_maxIncidents));
                _snapshot = [.. _incidents];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _diagnostic = $"Incident file {_filePath} was not used ({ex.Message}); it is replaced at the next incident.";
        }
    }

    private struct PressureState
    {
        public int Index;
        public bool Above;
        public bool Reported;
        public long Since;
        public DateTimeOffset SinceTime;
    }

    private sealed class HangState(HungWindow window, long firstSeen, DateTimeOffset firstSeenTime)
    {
        public HungWindow Window { get; } = window;
        public long FirstSeen { get; } = firstSeen;
        public DateTimeOffset FirstSeenTime { get; } = firstSeenTime;
        public long LastSeen { get; set; }
        public bool Reported { get; set; }
    }

    /// <summary>The polling thread: polls, then waits for the interval or a stop (a monitor wait: nothing to dispose).</summary>
    private sealed class HangLoop
    {
        private readonly object _gate = new();
        private readonly Thread _thread;
        private bool _stop;

        private HangLoop(IncidentRecorder owner)
        {
            _thread = new Thread(() =>
            {
                while (true)
                {
                    lock (_gate)
                    {
                        if (_stop)
                        {
                            return;
                        }
                    }

                    owner.PollHangs();
                    lock (_gate)
                    {
                        if (!_stop)
                        {
                            Monitor.Wait(_gate, owner.HangPollInterval);
                        }
                    }
                }
            })
            {
                IsBackground = true,
                Name = "HELM hang detection",
            };
        }

        public static HangLoop Start(IncidentRecorder owner)
        {
            var loop = new HangLoop(owner);
            loop._thread.Start();
            return loop;
        }

        /// <summary>Ends the current wait early (the interval changed).</summary>
        public void Wake()
        {
            lock (_gate)
            {
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>Ends the thread after its current poll; with <paramref name="wait"/>, waits for that (unless called from it).</summary>
        public void Stop(bool wait)
        {
            lock (_gate)
            {
                _stop = true;
                Monitor.PulseAll(_gate);
            }

            if (wait && Thread.CurrentThread != _thread)
            {
                _thread.Join();
            }
        }
    }
}
