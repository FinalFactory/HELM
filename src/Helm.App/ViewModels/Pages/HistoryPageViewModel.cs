using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.History;
using Helm.App.ViewModels.Incidents;
using Helm.App.ViewModels.Palette;
using Helm.Core.Processes;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels.Pages;

/// <summary>Time span of the History page's graphs.</summary>
public enum HistorySpan
{
    Hour,
    Day,

    /// <summary>Everything the history retains (the reach of its coarsest tier).</summary>
    Max,
}

/// <summary>
/// The History page (spec sections 5 and 7): long-range graphs of any sensors on one shared time axis and cursor,
/// log or linear time over 1 h, 24 h or everything retained. Clicking pins a moment (A) with the values of every
/// graph and the busiest processes then; a second click pins B to compare both side by side. Dragging selects a
/// range to zoom into with linear time; Esc goes back. The sensors, the span and the axis mode are kept in the display
/// settings (<see cref="DisplaySettings.HistorySensors"/>, <see cref="DisplaySettings.HistorySpan"/>,
/// <see cref="DisplaySettings.HistoryLogarithmic"/>), so the page looks the same after a restart. Incidents are marked on
/// every graph.
/// </summary>
/// <remarks>
/// Values arrive through the session's events, marshalled with <see cref="UiCoalescer"/>: at most one update per
/// sample. Graphs redraw on a new sample only while live; a zoomed range is fixed, so it does not reload.
/// </remarks>
public sealed partial class HistoryPageViewModel : PageViewModel, ITimeAxisMode, IOpensIncidents
{
    /// <summary>More graphs than this would be too short to read.</summary>
    public const int MaxGraphs = 8;

    /// <summary>The shortest range a zoom shows; finer than this the 1 s buckets would be wider than the pixels.</summary>
    public static readonly TimeSpan MinimumZoom = TimeSpan.FromSeconds(30);

    /// <summary>A pinned moment this recent may still be filling, so it is refreshed with new samples.</summary>
    private static readonly TimeSpan RecentMoment = TimeSpan.FromMinutes(3);

    private const int TopProcesses = 10;

    private static readonly SensorRole[] DefaultRoles =
    [
        SensorRole.CpuTotalUtilization, SensorRole.MemoryUsed, SensorRole.GpuUtilization,
        SensorRole.NetworkTotalReceiveRate, SensorRole.DiskTotalReadRate,
    ];

    private readonly IHelmSession _session;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _settings;
    private readonly UiCoalescer _incidents;
    private readonly Dictionary<SensorId, IDisposable> _requests = [];

    /// <summary>Saved sensors that are not in the catalog (yet): kept in the settings, added when they appear.</summary>
    private readonly List<string> _pending = [];
    private DisplaySettings _display;
    private ValueFormatter _formatter;
    private MetricPalette _palette;
    private SensorCatalog? _pickerCatalog;
    private bool _defaultsAdded;
    private bool _active;
    private bool _collecting = true;

    /// <summary>The user chose the graphs (rather than the page defaults): the list is saved.</summary>
    private bool _customSensors;

    /// <summary>State is being taken from the settings: nothing is saved back.</summary>
    private bool _loading;

    /// <param name="session">Data source.</param>
    /// <param name="post">Marshals work to the UI thread; null uses the dispatcher, tests pass an inline runner.</param>
    public HistoryPageViewModel(IHelmSession session, Action<Action>? post = null)
        : base("history", "History")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _display = session.Settings.Display;
        _formatter = ValueFormatter.From(_display);
        _palette = new MetricPalette(_display);
        MaxRetained = MaxRetainedOf(session);
        Timeline = new HistoryTimeline(session.History, TimeAxis.Default);
        Timeline.Marks.Changed += OnMarksChanged;
        Timeline.OpenMarker = id => IncidentRequested?.Invoke(id);
        Picker = new SensorPickerViewModel(Toggle);

        // After the timeline exists: the change handlers rebuild its axis.
        _loading = true;
        Span = ParseSpan(_display.HistorySpan);
        IsLogarithmic = _display.HistoryLogarithmic;
        _pending.AddRange(_display.HistorySensors.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct());
        _customSensors = _pending.Count > 0;
        _loading = false;
        Timeline.Axis = LiveAxis();

        _samples = new UiCoalescer(OnSampleArrived, post);
        _settings = new UiCoalescer(ApplySettings, post);
        _incidents = new UiCoalescer(UpdateMarkers, post);
        session.SampleArrived += _samples.Request;
        session.SettingsChanged += _settings.Request;
        session.IncidentRecorded += OnIncidentRecorded;
        UpdateMarkers();
        OnSample();
        UpdateRangeText();
    }

    /// <summary>Raised with the incident whose marker was clicked.</summary>
    public event Action<Guid>? IncidentRequested;

    /// <summary>Upper-case micro label.</summary>
    public string Label => Title.ToUpperInvariant();

    /// <summary>How many samples the page processed; tests use it to prove a hidden page does no work.</summary>
    public int UpdateCount { get; private set; }

    public HistoryTimeline Timeline { get; }

    public ObservableCollection<HistoryGraphViewModel> Graphs { get; } = [];

    public SensorPickerViewModel Picker { get; }

    /// <summary>How far back the history reaches: the span of its coarsest tier.</summary>
    public TimeSpan MaxRetained { get; }

    /// <summary>"Max", with the retained span when it differs from the other choices ("Max · 7 d").</summary>
    public string MaxLabel => MaxRetained == TimeSpan.FromHours(24) || MaxRetained == TimeSpan.FromHours(1)
        ? "Max"
        : "Max · " + ValueFormatter.FormatAge(MaxRetained);

    [ObservableProperty]
    public partial HistorySpan Span { get; set; } = HistorySpan.Day;

    [ObservableProperty]
    public partial bool IsLogarithmic { get; set; }

    [ObservableProperty]
    public partial bool IsPickerOpen { get; set; }

    /// <summary>"last 24 h · log time", or the zoomed range.</summary>
    [ObservableProperty]
    public partial string RangeText { get; private set; } = "";

    [ObservableProperty]
    public partial bool HasSelection { get; private set; }

    /// <summary>"selected 14:02:10 – 14:07:40" while a range is selected.</summary>
    [ObservableProperty]
    public partial string SelectionText { get; private set; } = "";

    [ObservableProperty]
    public partial MomentViewModel? PinA { get; private set; }

    [ObservableProperty]
    public partial MomentViewModel? PinB { get; private set; }

    /// <summary>Two moments pinned: the side panel shows them side by side.</summary>
    [ObservableProperty]
    public partial bool IsComparing { get; private set; }

    /// <summary>No moment pinned: the side panel explains how to pin one.</summary>
    [ObservableProperty]
    public partial bool HasNoPin { get; private set; } = true;

    /// <summary>The picker is closed: the side panel shows the moments.</summary>
    public bool IsMomentPanelVisible => !IsPickerOpen;

    public bool IsHourSpan => Span == HistorySpan.Hour;
    public bool IsDaySpan => Span == HistorySpan.Day;
    public bool IsMaxSpan => Span == HistorySpan.Max;
    public bool IsLive => !Timeline.IsZoomed;
    public bool IsZoomed => Timeline.IsZoomed;

    /// <summary>The picker can add another graph.</summary>
    public bool CanAddGraph => Graphs.Count < MaxGraphs;

    /// <summary>Every graph was removed (or the platform has none of the default sensors).</summary>
    public bool HasNoGraphs => Graphs.Count == 0;

    /// <summary>Why there are no graphs: none chosen, or no sample yet to know the sensors.</summary>
    public string NoGraphsText => _collecting
        ? Processes.SensorPageSupport.Collecting
        : "No graphs. Add sensors with + Sensors.";

    /// <summary>Requests the on-demand sensors the graphs show while the page is visible.</summary>
    public override void SetActive(bool active)
    {
        _active = active;
        UpdateRequests();
        if (active)
        {
            OnSample();
        }
    }

    [RelayCommand]
    private void SetSpan(HistorySpan span) => Span = span;

    [RelayCommand]
    private void SetLogarithmic() => IsLogarithmic = true;

    [RelayCommand]
    private void SetLinear() => IsLogarithmic = false;

    [RelayCommand]
    private void TogglePicker() => IsPickerOpen = !IsPickerOpen;

    /// <summary>Zooms into the selected range with linear time.</summary>
    [RelayCommand]
    private void ZoomToSelection()
    {
        var marks = Timeline.Marks;
        if (marks.SelectionStart is not { } start || marks.SelectionEnd is not { } end)
        {
            return;
        }

        if (end - start < MinimumZoom)
        {
            var middle = start + (end - start) / 2;
            start = middle - MinimumZoom / 2;
            end = middle + MinimumZoom / 2;
        }

        Timeline.IsZoomed = true;
        Timeline.Axis = new TimeAxis(end - start, Knee(), TimeAxisMode.Linear);
        Timeline.Now = end;
        marks.ClearSelection();
        OnZoomChanged();
    }

    /// <summary>Back to the live axis that follows new samples.</summary>
    [RelayCommand]
    private void ZoomOut()
    {
        if (!Timeline.IsZoomed)
        {
            return;
        }

        Timeline.IsZoomed = false;
        Timeline.Axis = LiveAxis();
        Timeline.Now = LatestTime();
        OnZoomChanged();
    }

    /// <summary>Esc: drops the selection, else leaves the zoom, else clears the pins.</summary>
    [RelayCommand]
    private void Escape()
    {
        if (Timeline.Marks.SelectionStart is not null)
        {
            Timeline.Marks.ClearSelection();
        }
        else if (Timeline.IsZoomed)
        {
            ZoomOut();
        }
        else if (IsPickerOpen)
        {
            IsPickerOpen = false;
        }
        else
        {
            Timeline.Marks.ClearPins();
        }
    }

    [RelayCommand]
    private void ClearPins() => Timeline.Marks.ClearPins();

    /// <summary>Shows or hides a sensor's graph (the picker's rows).</summary>
    internal void Toggle(SensorId id)
    {
        var existing = Graphs.FirstOrDefault(g => g.Sensor == id);
        if (existing is not null)
        {
            Remove(existing);
            return;
        }

        var snapshot = _session.Latest;
        if (Graphs.Count < MaxGraphs && snapshot.Catalog.TryGetSensor(id, out var sensor))
        {
            Add(snapshot, sensor);
            UpdateRequests();
            OnGraphsChanged();
            _customSensors = true;
            Save();
        }
    }

    /// <summary>
    /// Shows a moment (an incident's "Show in History"): back to the live axis, wide enough to reach it, and pinned as
    /// moment A.
    /// </summary>
    public void ShowMoment(DateTimeOffset moment)
    {
        ZoomOut();
        if (LatestTime() - moment > SpanLength())
        {
            Span = LatestTime() - moment <= TimeSpan.FromHours(24) ? HistorySpan.Day : HistorySpan.Max;
        }

        IsPickerOpen = false;
        Timeline.Marks.ClearPins();
        Timeline.Marks.Pin(moment);
    }

    partial void OnSpanChanged(HistorySpan value)
    {
        OnPropertyChanged(nameof(IsHourSpan));
        OnPropertyChanged(nameof(IsDaySpan));
        OnPropertyChanged(nameof(IsMaxSpan));
        if (!Timeline.IsZoomed)
        {
            Timeline.Axis = LiveAxis();
        }

        UpdateRangeText();
        Save();
    }

    partial void OnIsLogarithmicChanged(bool value)
    {
        if (!Timeline.IsZoomed)
        {
            Timeline.Axis = LiveAxis();
        }

        UpdateRangeText();
        Save();
    }

    partial void OnIsPickerOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMomentPanelVisible));
        if (value)
        {
            RefreshPicker(force: true);
        }
    }

    private TimeAxis LiveAxis() =>
        new(SpanLength(), Knee(), IsLogarithmic ? TimeAxisMode.Logarithmic : TimeAxisMode.Linear);

    private TimeSpan SpanLength() => Span switch
    {
        HistorySpan.Hour => TimeSpan.FromHours(1),
        HistorySpan.Day => TimeSpan.FromHours(24),
        _ => MaxRetained,
    };

    private TimeSpan Knee() => TimeAxis.KneeOf(_display);

    /// <summary>The settings value of a span (<see cref="DisplaySettings.HistorySpans"/>).</summary>
    public static string SpanKey(HistorySpan span) => span switch
    {
        HistorySpan.Hour => "1h",
        HistorySpan.Day => "24h",
        _ => "max",
    };

    /// <summary>A span from the settings; unknown values are the default (24 h).</summary>
    public static HistorySpan ParseSpan(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "1h" => HistorySpan.Hour,
        "max" => HistorySpan.Max,
        _ => HistorySpan.Day,
    };

    /// <summary>
    /// Writes the page's state into the display settings when it differs from them. The graph list is saved only once
    /// the user chose graphs; until then it stays empty, which means "the page's defaults".
    /// </summary>
    private void Save()
    {
        if (_loading)
        {
            return;
        }

        var settings = _session.Settings;
        var display = settings.Display;
        List<string> sensors = _customSensors ? [.. Graphs.Select(static g => g.Sensor.Value), .. _pending] : [];
        var span = SpanKey(Span);
        if (display.HistorySensors.SequenceEqual(sensors, StringComparer.Ordinal) && display.HistorySpan == span &&
            display.HistoryLogarithmic == IsLogarithmic)
        {
            return;
        }

        display.HistorySensors = sensors;
        display.HistorySpan = span;
        display.HistoryLogarithmic = IsLogarithmic;
        _display = display;
        // A failed apply (another setting is invalid in the file) leaves the page as it is; nothing to show here.
        _session.ApplySettings(settings);
    }

    private static TimeSpan MaxRetainedOf(IHelmSession session)
    {
        var max = TimeSpan.Zero;
        foreach (var tier in session.History.Tiers)
        {
            max = tier.Span > max ? tier.Span : max;
        }

        return max > TimeSpan.Zero ? max : TimeSpan.FromHours(24);
    }

    private DateTimeOffset LatestTime()
    {
        var latest = _session.Latest;
        return latest.Sequence > 0 ? latest.Time : Timeline.Now;
    }

    /// <summary>A hidden page skips samples (nothing shows them); <see cref="SetActive"/> catches up when it is shown.</summary>
    private void OnSampleArrived()
    {
        if (_active)
        {
            OnSample();
        }
    }

    private void OnSample()
    {
        UpdateCount++;
        var snapshot = _session.Latest;
        _collecting = Processes.SensorPageSupport.IsCollecting(snapshot.Catalog);
        if (!_defaultsAdded && snapshot.Catalog.Sensors.Count > 0)
        {
            _defaultsAdded = true;
            AddDefaults(snapshot);
        }
        else if (_pending.Count > 0 && !ReferenceEquals(snapshot.Catalog, _pendingCatalog))
        {
            AddPending(snapshot);
        }

        if (!Timeline.IsZoomed && snapshot.Sequence > 0)
        {
            Timeline.Now = snapshot.Time;
        }

        foreach (var graph in Graphs)
        {
            graph.SetLatest(snapshot.Get(graph.Sensor));
        }

        if (IsPickerOpen)
        {
            RefreshPicker(force: false);
        }

        // A moment in the newest buckets is still being filled; older ones are final.
        var marks = Timeline.Marks;
        if (IsRecent(marks.PinA, snapshot.Time) || IsRecent(marks.PinB, snapshot.Time))
        {
            UpdateMoments();
        }
    }

    private static bool IsRecent(DateTimeOffset? moment, DateTimeOffset now) =>
        moment is { } time && now - time < RecentMoment;

    private void AddDefaults(SensorSnapshot snapshot)
    {
        if (_customSensors)
        {
            AddPending(snapshot);
            return;
        }

        foreach (var role in DefaultRoles)
        {
            if (snapshot.Catalog.FindFirst(role) is { } sensor && Graphs.All(g => g.Sensor != sensor.Id))
            {
                Add(snapshot, sensor);
            }
        }

        UpdateRequests();
        OnGraphsChanged();
    }

    /// <summary>The catalog <see cref="_pending"/> was last checked against.</summary>
    private SensorCatalog? _pendingCatalog;

    /// <summary>Adds the saved sensors the catalog has now, in their saved order.</summary>
    private void AddPending(SensorSnapshot snapshot)
    {
        _pendingCatalog = snapshot.Catalog;
        var added = false;
        for (var i = 0; i < _pending.Count;)
        {
            if (Graphs.Count < MaxGraphs && snapshot.Catalog.TryGetSensor(new SensorId(_pending[i]), out var sensor))
            {
                _pending.RemoveAt(i);
                if (Graphs.All(g => g.Sensor != sensor.Id))
                {
                    Add(snapshot, sensor);
                    added = true;
                }
            }
            else
            {
                i++;
            }
        }

        if (added)
        {
            UpdateRequests();
            OnGraphsChanged();
        }
    }

    private void Add(SensorSnapshot snapshot, SensorDescriptor sensor)
    {
        var graph = new HistoryGraphViewModel(Timeline, sensor, HistorySensorStyle.TitleOf(snapshot.Catalog, sensor),
            HistorySensorStyle.ColorOf(snapshot.Catalog, sensor, _palette), HistorySensorStyle.MaximumOf(snapshot, sensor),
            _formatter, Remove);
        graph.SetLatest(snapshot.Get(sensor.Id));
        Graphs.Add(graph);
    }

    private void Remove(HistoryGraphViewModel graph)
    {
        if (Graphs.Remove(graph))
        {
            UpdateRequests();
            OnGraphsChanged();
            _customSensors = true;
            Save();
        }
    }

    private void OnGraphsChanged()
    {
        OnPropertyChanged(nameof(CanAddGraph));
        OnPropertyChanged(nameof(HasNoGraphs));
        OnPropertyChanged(nameof(NoGraphsText));
        Picker.SetShown(id => Graphs.Any(g => g.Sensor == id));
        UpdateMoments();
    }

    /// <summary>On-demand (high-cost) sensors are sampled only while requested: while the page shows them.</summary>
    private void UpdateRequests()
    {
        var wanted = new HashSet<SensorId>();
        if (_active)
        {
            foreach (var graph in Graphs)
            {
                if (graph.Descriptor.Cost == SensorCost.High)
                {
                    wanted.Add(graph.Sensor);
                }
            }
        }

        foreach (var (id, token) in _requests.ToArray())
        {
            if (!wanted.Contains(id))
            {
                token.Dispose();
                _requests.Remove(id);
            }
        }

        foreach (var id in wanted)
        {
            if (!_requests.ContainsKey(id))
            {
                _requests[id] = _session.RequestSensor(id);
            }
        }
    }

    private void RefreshPicker(bool force)
    {
        var catalog = _session.Latest.Catalog;
        if (!force && ReferenceEquals(catalog, _pickerCatalog))
        {
            return;
        }

        _pickerCatalog = catalog;
        var history = _session.History;
        var options = new List<SensorOptionViewModel>();
        foreach (var sensor in catalog.Sensors)
        {
            var onDemand = sensor.Cost == SensorCost.High;
            if (!onDemand && !history.Contains(sensor.Id))
            {
                continue;
            }

            var brush = MetricPalette.Brush(HistorySensorStyle.ColorOf(catalog, sensor, _palette));
            var detail = UnitLabel(sensor) + (onDemand ? " · on demand" : "");
            options.Add(new SensorOptionViewModel(Picker, sensor.Id, HistorySensorStyle.TitleOf(catalog, sensor), detail,
                brush));
        }

        Picker.SetOptions(options);
        Picker.SetShown(id => Graphs.Any(g => g.Sensor == id));
    }

    /// <summary>The unit a sensor is shown in, from formatting a sample value ("%", "GiB", "Mbit/s").</summary>
    private string UnitLabel(SensorDescriptor sensor) => _formatter.Format(new SensorValue(1), sensor).Unit;

    private void OnMarksChanged()
    {
        var marks = Timeline.Marks;
        HasSelection = marks.HasSelection;
        var now = LatestTime();
        SelectionText = marks.SelectionStart is { } start && marks.SelectionEnd is { } end
            ? "selected " + ValueFormatter.FormatMoment(start, now) + " – " + ValueFormatter.FormatMoment(end, now)
            : "";
        UpdateMoments();
    }

    private void OnZoomChanged()
    {
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(IsZoomed));
        UpdateRangeText();
    }

    private void UpdateRangeText()
    {
        if (Timeline.IsZoomed)
        {
            var end = Timeline.Now;
            var now = LatestTime();
            RangeText = ValueFormatter.FormatMoment(end - Timeline.Axis.Span, now) + " – " +
                ValueFormatter.FormatMoment(end, now) + " · linear time";
            return;
        }

        RangeText = "last " + ValueFormatter.FormatAge(SpanLength()) + (IsLogarithmic ? " · log time" : " · linear time");
    }

    private void UpdateMoments()
    {
        var marks = Timeline.Marks;
        PinA = marks.PinA is { } a ? CreateMoment(MomentSlot.A, a) : null;
        PinB = marks.PinB is { } b ? CreateMoment(MomentSlot.B, b) : null;
        IsComparing = PinB is not null;
        HasNoPin = PinA is null;
        foreach (var graph in Graphs)
        {
            graph.SetPins(PinA is { } pinA ? graph.Format(ValueAt(graph.Sensor, pinA.Time)) : null,
                PinB is { } pinB ? graph.Format(ValueAt(graph.Sensor, pinB.Time)) : null);
        }
    }

    private MomentViewModel CreateMoment(MomentSlot slot, DateTimeOffset time)
    {
        var values = Graphs.Select(g => new MomentValueViewModel(g.Title, g.Brush, g.Format(ValueAt(g.Sensor, time))))
            .ToList();

        var processHistory = _session.ProcessHistory;
        var processes = MomentProcessViewModel.From(processHistory.GetTop(time, TopProcesses), _formatter);

        var message = processes.Count > 0 ? ""
            : processHistory is EmptyProcessHistory
                ? "Per-process history is off or not available here. Turn it on in Settings → Collection."
                : "No process was busy enough to be recorded then (or HELM was not running).";
        var now = LatestTime();
        return new MomentViewModel(slot, time, ValueFormatter.FormatMoment(time, now),
            ValueFormatter.FormatAgo(now - time), values, processes, message, Timeline.Marks.Unpin);
    }

    /// <summary>Average of the history bucket containing the moment; NaN for a gap.</summary>
    private double ValueAt(SensorId sensor, DateTimeOffset moment)
    {
        var history = _session.History;
        if (history.Tiers.Count == 0)
        {
            return double.NaN;
        }

        Span<Core.History.HistoryPoint> point = stackalloc Core.History.HistoryPoint[1];
        return history.Read(sensor, moment, moment, history.Tiers[0].Resolution, point) > 0 && !point[0].IsGap
            ? point[0].Average
            : double.NaN;
    }

    private void OnIncidentRecorded(Core.Diagnosis.Incident incident) => _incidents.Request();

    private void UpdateMarkers() => Timeline.Markers = IncidentText.Markers(_session.Incidents);

    private void ApplySettings()
    {
        var previous = _display;
        _display = _session.Settings.Display;
        var looks = !SameLook(previous, _display);
        _formatter = ValueFormatter.From(_display);
        _palette = new MetricPalette(_display);

        // The page's own state from the settings (its own save, or the file edited by hand).
        _loading = true;
        Span = ParseSpan(_display.HistorySpan);
        IsLogarithmic = _display.HistoryLogarithmic;
        _loading = false;
        if (!Timeline.IsZoomed)
        {
            Timeline.Axis = LiveAxis();
        }

        var saved = _display.HistorySensors.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        List<string> shown = _customSensors ? [.. Graphs.Select(static g => g.Sensor.Value), .. _pending] : [];
        var sensorsChanged = !saved.SequenceEqual(shown, StringComparer.Ordinal);
        if (!looks && !sensorsChanged)
        {
            return;
        }

        // Graphs carry formatter and colour: rebuild them (for the same sensors, or the saved ones).
        var snapshot = _session.Latest;
        var sensors = Graphs.Select(static g => g.Sensor.Value).ToList();
        Graphs.Clear();
        if (sensorsChanged)
        {
            _pending.Clear();
            _pending.AddRange(saved);
            _customSensors = saved.Count > 0;
            _pendingCatalog = null;
            if (_defaultsAdded)
            {
                AddDefaults(snapshot);
            }
        }
        else
        {
            foreach (var id in sensors)
            {
                if (snapshot.Catalog.TryGetSensor(new SensorId(id), out var sensor))
                {
                    Add(snapshot, sensor);
                }
            }

            UpdateRequests();
        }

        if (IsPickerOpen)
        {
            RefreshPicker(force: true);
        }

        OnGraphsChanged();
    }

    /// <summary>Whether two display settings format and colour graphs alike (otherwise graphs are rebuilt).</summary>
    private static bool SameLook(DisplaySettings a, DisplaySettings b) =>
        a.NetworkUnit == b.NetworkUnit && a.TemperatureUnit == b.TemperatureUnit && a.Accent == b.Accent &&
        a.TimeAxisKneeSeconds.Equals(b.TimeAxisKneeSeconds) && a.MetricColors.Count == b.MetricColors.Count &&
        a.MetricColors.All(pair => b.MetricColors.TryGetValue(pair.Key, out var color) && color == pair.Value);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.SampleArrived -= _samples.Request;
            _session.SettingsChanged -= _settings.Request;
            _session.IncidentRecorded -= OnIncidentRecorded;
            Timeline.Marks.Changed -= OnMarksChanged;
            foreach (var token in _requests.Values)
            {
                token.Dispose();
            }

            _requests.Clear();
        }

        base.Dispose(disposing);
    }
}
