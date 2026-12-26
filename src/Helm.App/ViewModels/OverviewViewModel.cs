using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Graphs;
using Helm.App.ViewModels.Incidents;
using Helm.App.ViewModels.Palette;
using Helm.Core.History;
using Helm.Core.Sensors;
using Helm.Runtime;
using Helm.Runtime.Settings;

namespace Helm.App.ViewModels;

/// <summary>
/// The Overview page (spec section 6): the CPU card on top (value, clock, temperature, power, graph, per-thread heat
/// strip), below it one graph card per vital (memory, network, GPU, disk, in the order of
/// <see cref="DisplaySettings.OverviewTiles"/>) on one shared time axis and cursor, and the process panel. Every card's
/// header carries the current value, so there is no separate vitals strip. Reads the session on the UI thread when a
/// sample arrives (coalesced). Sensors are found by role, so every platform fills the same page; a missing sensor shows
/// a dash, and a vital the machine has no sensor for shows a short explanation instead of an empty graph.
/// </summary>
public sealed partial class OverviewViewModel : PageViewModel, ITimeAxisMode, IOpensIncidents
{
    /// <summary>
    /// How often the process panel asks for a fresh list. Reading every process is the collector's most expensive
    /// call (~25 ms of CPU on Windows), and the panel is a glance at the busiest ones: the Processes page keeps the
    /// fast process interval.
    /// </summary>
    internal static readonly TimeSpan ProcessRefresh = TimeSpan.FromSeconds(5);

    private const string Separator = " · ";

    private readonly IHelmSession _session;
    private readonly UiCoalescer _samples;
    private readonly UiCoalescer _processes;
    private readonly UiCoalescer _settings;
    private readonly UiCoalescer _incidents;
    private bool _markersPending;
    private readonly CpuCoreSensors _cores = new();
    private ValueFormatter _formatter;
    private DisplaySettings _display;
    private Dictionary<string, VitalViewModel> _cardsByKey = [];
    private int _gpuCatalogVersion = -1;
    private SensorDescriptor? _gpu;
    private bool _hidden;
    private bool _shown;
    private bool _stale;
    private bool _pulse;
    private bool _processesAsked;

    public OverviewViewModel(IHelmSession session, Action<Action>? post = null)
        : base("overview", "Overview")
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        var settings = session.Settings;
        _display = settings.Display;
        _pulse = settings.Collection.PerProcessHistory;
        _formatter = ValueFormatter.From(_display);
        Palette = new MetricPalette(_display);
        IsLogarithmic = _display.LogarithmicTimeByDefault;
        Axis = CreateAxis();
        History = session.History;
        FormatPercent = FormatPercentValue;
        FormatPercentAxis = FormatPercentAxisValue;
        FormatMemory = FormatMemoryValue;
        FormatNetwork = FormatNetworkValue;
        FormatDiskRate = FormatDiskRateValue;
        FormatMemoryAxis = FormatMemoryAxisValue;
        FormatNetworkAxis = FormatNetworkAxisValue;
        FormatDiskRateAxis = FormatDiskRateAxisValue;
        NetworkCeiling = NetworkCeilingValue;
        DiskCeiling = static peak => ValueFormatter.ScaleCeiling(peak, SensorUnit.BytePerSecond);
        Cards = CreateCards();

        _samples = new UiCoalescer(OnSample, post);
        _processes = new UiCoalescer(OnProcesses, post);
        _settings = new UiCoalescer(ApplySettings, post);
        _incidents = new UiCoalescer(UpdateMarkers, post);
        session.SampleArrived += _samples.Request;
        session.ProcessesUpdated += _processes.Request;
        session.SettingsChanged += _settings.Request;
        session.IncidentRecorded += OnIncidentRecorded;
        Processes.SelectionChanged += OnProcessSelectionChanged;
        UpdateMarkers();

        UpdateValues();
        UpdateProcesses();
    }

    public MetricPalette Palette { get; private set; }

    public IHistoryReader History { get; }

    /// <summary>The cursor shared by all graphs on this page.</summary>
    public GraphCursor Cursor { get; } = new();

    public ProcessTableViewModel Processes { get; } = new();

    /// <summary>How many times values were refreshed; tests use it to prove coalescing.</summary>
    public int UpdateCount { get; private set; }

    /// <summary>The graph cards below the CPU card, in the order of the settings.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<VitalViewModel> Cards { get; private set; }

    /// <summary>Whether the CPU card is shown: the settings list the CPU, or there is no other card.</summary>
    [ObservableProperty]
    public partial bool ShowCpu { get; private set; } = true;

    [ObservableProperty]
    public partial bool HasCards { get; private set; } = true;

    /// <summary>Columns of the card grid: two, or one for a single card.</summary>
    [ObservableProperty]
    public partial int CardColumns { get; private set; } = 2;

    /// <summary>The card grid's row in the page grid: below the CPU card, or the whole height without it.</summary>
    [ObservableProperty]
    public partial int CardsRow { get; private set; } = 1;

    [ObservableProperty]
    public partial int CardsRowSpan { get; private set; } = 1;

    /// <summary>The CPU card's row span: the whole height when there are no other cards.</summary>
    [ObservableProperty]
    public partial int CpuRowSpan { get; private set; } = 1;

    [ObservableProperty]
    public partial DateTimeOffset Now { get; private set; }

    [ObservableProperty]
    public partial bool IsLogarithmic { get; set; }

    [ObservableProperty]
    public partial TimeAxis Axis { get; private set; }

    [ObservableProperty]
    public partial SensorId? CpuSensor { get; private set; }

    [ObservableProperty]
    public partial string CpuValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string CpuUnit { get; private set; } = "";

    /// <summary>Threads, average clock and package temperature ("32 threads · 4.85 GHz · 61 °C").</summary>
    [ObservableProperty]
    public partial string CpuDetail { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Package power (" · 120 W"); empty when the machine has no package power sensor.</summary>
    [ObservableProperty]
    public partial string CpuPower { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<double> CoreLoads { get; private set; } = [];

    [ObservableProperty]
    public partial SensorId? MemorySensor { get; private set; }

    [ObservableProperty]
    public partial string MemoryValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string MemoryTotalText { get; private set; } = "";

    /// <summary>Top of the memory graph: installed memory, or NaN to scale to the data.</summary>
    [ObservableProperty]
    public partial double MemoryMaximum { get; private set; } = double.NaN;

    [ObservableProperty]
    public partial SensorId? NetworkSensor { get; private set; }

    [ObservableProperty]
    public partial string NetworkValue { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string NetworkUnit { get; private set; } = "";

    /// <summary>Recorded incidents, marked on every graph (a click on a marker opens the incident).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<GraphMarker> Markers { get; private set; } = [];

    /// <summary>Raised with the incident whose marker was clicked.</summary>
    public event Action<Guid>? IncidentRequested;

    /// <summary>Raised with the PID of a process the user asked to open on the Processes page.</summary>
    public event Action<int>? ProcessRequested;

    /// <summary>Whether a process is currently selected in the Overview's process list.</summary>
    [ObservableProperty]
    public partial bool HasSelectedProcess { get; private set; }

    /// <summary>Short summary of the selected process ("Firefox ×12 · PID 5302") for the jump bar.</summary>
    [ObservableProperty]
    public partial string SelectedProcessSummary { get; private set; } = "";

    public Color CpuColor => Palette.Cpu;

    /// <summary>The CPU card's colour dot.</summary>
    public IBrush CpuBrush => MetricPalette.Brush(Palette.Cpu);
    public Color MemoryColor => Palette.Memory;
    public Color NetworkColor => Palette.Network;

    /// <summary>Cursor text for percentages ("34.5 %").</summary>
    public Func<double, string> FormatPercent { get; }

    /// <summary>Value-axis labels for percentages ("100", "50", "0").</summary>
    public Func<double, string> FormatPercentAxis { get; }
    public Func<double, string> FormatMemory { get; }
    public Func<double, string> FormatNetwork { get; }
    public Func<double, string> FormatDiskRate { get; }

    /// <summary>Value-axis labels of the memory, network and disk cards: round, without fixed decimals ("64 GiB").</summary>
    public Func<double, string> FormatMemoryAxis { get; }
    public Func<double, string> FormatNetworkAxis { get; }
    public Func<double, string> FormatDiskRateAxis { get; }

    /// <summary>Axis tops of the network and disk cards, round in the unit shown (bit/s decimal, bytes binary).</summary>
    public Func<double, double> NetworkCeiling { get; }
    public Func<double, double> DiskCeiling { get; }

    /// <summary>
    /// A hidden Overview skips samples and process lists (nothing shows them) and catches up when it is shown again.
    /// Shown, it asks for a fresh process list every <see cref="ProcessRefresh"/> instead of keeping the session at
    /// the fast process interval.
    /// </summary>
    public override void SetActive(bool active)
    {
        _hidden = !active;
        _shown = active;
        if (active)
        {
            AskForProcesses();
        }
        else
        {
            _processesAsked = false;
            _session.ProcessesVisible = false;
        }

        if (active && _stale)
        {
            _stale = false;
            UpdateValues();
            UpdateProcesses();
        }
    }

    [RelayCommand]
    private void SetLogarithmic() => IsLogarithmic = true;

    [RelayCommand]
    private void SetLinear() => IsLogarithmic = false;

    [RelayCommand]
    private void OpenIncident(Guid id) => IncidentRequested?.Invoke(id);

    /// <summary>Jumps to the Processes page with the selected process revealed and its details open.</summary>
    [RelayCommand]
    private void OpenSelectedProcess() => OpenProcess(Processes.SelectedRow);

    /// <summary>Jumps to the Processes page for <paramref name="row"/> (double-click or Enter in the process list).</summary>
    [RelayCommand]
    private void OpenProcess(ProcessRowViewModel? row)
    {
        if (row is not null)
        {
            ProcessRequested?.Invoke(row.ProcessId);
        }
    }

    private void OnProcessSelectionChanged()
    {
        if (Processes.SelectedRow is { } row)
        {
            HasSelectedProcess = true;
            var count = row.CountText.Length > 0 ? " " + row.CountText : "";
            SelectedProcessSummary = string.Create(CultureInfo.InvariantCulture,
                $"{row.Name}{count}{Separator}PID {row.ProcessId}");
        }
        else
        {
            HasSelectedProcess = false;
            SelectedProcessSummary = "";
        }
    }

    partial void OnIsLogarithmicChanged(bool value) => Axis = CreateAxis();

    partial void OnAxisChanged(TimeAxis value)
    {
        foreach (var card in Cards ?? [])
        {
            card.Axis = value;
        }
    }

    partial void OnMarkersChanged(IReadOnlyList<GraphMarker> value)
    {
        foreach (var card in Cards ?? [])
        {
            card.Markers = value;
        }
    }

    private void OnIncidentRecorded(Core.Diagnosis.Incident incident) => _incidents.Request();

    private void UpdateMarkers()
    {
        // Incidents load with the platform; until then there is nothing to mark and reading would block the UI.
        if (!_session.IsReady)
        {
            _markersPending = true;
            return;
        }

        _markersPending = false;
        Markers = IncidentText.Markers(_session.Incidents);
    }

    private TimeAxis CreateAxis() => TimeAxis.FromSettings(_display, IsLogarithmic);

    private List<VitalViewModel> CreateCards()
    {
        var all = new Dictionary<string, VitalViewModel>(StringComparer.OrdinalIgnoreCase)
        {
            ["memory"] = new("memory", "Memory", Palette.Memory, History,
                "Memory use is not reported on this machine.")
            {
                ValueFormat = FormatMemory, AxisFormat = FormatMemoryAxis,
            },
            ["gpu"] = new("gpu", "GPU", Palette.Gpu, History, "No GPU reports its load on this machine.")
            {
                ValueFormat = FormatPercent, AxisFormat = FormatPercentAxis,
            },
            ["network"] = new("network", "Network", Palette.Network, History,
                "No network adapter reports its traffic on this machine.")
            {
                ValueFormat = FormatNetwork, AxisFormat = FormatNetworkAxis, ScaleCeiling = NetworkCeiling,
                PrimaryLegend = "down", SecondaryLegend = "up",
            },
            ["disk"] = new("disk", "Disk", Palette.Disk, History, "No disk reports its throughput on this machine.")
            {
                ValueFormat = FormatDiskRate, AxisFormat = FormatDiskRateAxis, ScaleCeiling = DiskCeiling,
                PrimaryLegend = "read", SecondaryLegend = "write",
            },
        };

        var listsCpu = false;
        var list = new List<VitalViewModel>();
        foreach (var key in _display.OverviewTiles)
        {
            if (string.Equals(key, "cpu", StringComparison.OrdinalIgnoreCase))
            {
                listsCpu = true;
            }
            else if (all.Remove(key, out var card))
            {
                card.Axis = Axis;
                card.Cursor = Cursor;
                card.Markers = Markers;
                card.MarkerCommand = OpenIncidentCommand;
                list.Add(card);
            }
        }

        // Without a CPU card the cards take the whole height; without cards the CPU card does.
        ShowCpu = listsCpu || list.Count == 0;
        HasCards = list.Count > 0;
        CardColumns = list.Count == 1 ? 1 : 2;
        CardsRow = ShowCpu ? 1 : 0;
        CardsRowSpan = ShowCpu ? 1 : 2;
        CpuRowSpan = HasCards ? 1 : 2;
        _cardsByKey = list.ToDictionary(static v => v.Key, StringComparer.OrdinalIgnoreCase);
        return list;
    }

    private void ApplySettings()
    {
        var settings = _session.Settings;
        _display = settings.Display;
        _pulse = settings.Collection.PerProcessHistory;
        _formatter = ValueFormatter.From(_display);
        Palette = new MetricPalette(_display);
        Axis = CreateAxis();
        Cards = CreateCards();
        OnPropertyChanged(nameof(CpuColor));
        OnPropertyChanged(nameof(CpuBrush));
        OnPropertyChanged(nameof(MemoryColor));
        OnPropertyChanged(nameof(NetworkColor));
        UpdateValues();
    }

    private void OnSample()
    {
        if (_markersPending && _session.IsReady)
        {
            UpdateMarkers();
        }

        if (_hidden)
        {
            _stale = true;
            return;
        }

        UpdateValues();
        var latest = _session.Latest;
        if (_shown && !_processesAsked && latest.Sequence > 0 && latest.Time - _session.Processes.Time >= ProcessRefresh)
        {
            AskForProcesses();
        }
    }

    private void OnProcesses()
    {
        if (_hidden)
        {
            _stale = true;
            return;
        }

        UpdateProcesses();
        if (_processesAsked && _pulse && HasCpuRates(_session.Processes))
        {
            // Got it: back to the background cadence until the next refresh is due.
            _processesAsked = false;
            _session.ProcessesVisible = false;
        }
    }

    /// <summary>
    /// The list carries CPU shares. The first list after the session started has none (a rate needs two reads), so
    /// the panel keeps asking until one does instead of showing dashes for a whole refresh interval.
    /// </summary>
    private static bool HasCpuRates(Core.Processes.ProcessSnapshot snapshot)
    {
        foreach (var process in snapshot.Processes)
        {
            if (!double.IsNaN(process.CpuPercent))
            {
                return true;
            }
        }

        return snapshot.Processes.Count == 0;
    }

    /// <summary>
    /// Sets <see cref="IHelmSession.ProcessesVisible"/> until the next list with CPU shares arrives. Only with
    /// per-process history on: the session then keeps reading processes in the background, so a pulse still gets CPU
    /// rates. Without it, switching visibility off stops the reads and the next list would have no rates, so the panel
    /// keeps the fast process interval as before.
    /// </summary>
    private void AskForProcesses()
    {
        _processesAsked = true;
        _session.ProcessesVisible = true;
    }

    private void UpdateProcesses()
    {
        Processes.Update(_session.Processes);
        if (HasSelectedProcess)
        {
            OnProcessSelectionChanged();
        }
    }

    private void UpdateValues()
    {
        UpdateCount++;
        var snapshot = _session.Latest;
        var catalog = snapshot.Catalog;
        var known = snapshot.Sequence > 0;
        if (known)
        {
            Now = snapshot.Time;
        }

        // CPU
        var cpu = catalog.FindFirst(SensorRole.CpuTotalUtilization);
        var cpuValue = _formatter.Format(Value(snapshot, cpu), SensorUnit.Percent);
        var clock = _formatter.Format(Value(snapshot, catalog.FindFirst(SensorRole.CpuAverageClock)), SensorUnit.Hertz);
        var temperature = _formatter.Format(Value(snapshot, catalog.FindFirst(SensorRole.CpuPackageTemperature)),
            SensorUnit.Celsius);
        var power = catalog.FindFirst(SensorRole.CpuPackagePower);
        var cores = _cores.Find(catalog);
        CpuSensor = cpu?.Id;
        CpuValue = cpuValue.Number;
        CpuUnit = cpuValue.Unit;
        CpuDetail = (cores.Count > 0 ? cores.Count.ToString(CultureInfo.InvariantCulture) + " threads" + Separator : "") +
            clock + Separator + temperature;
        CpuPower = power is null ? "" : Separator + _formatter.Format(Value(snapshot, power), SensorUnit.Watt);
        var loads = new double[cores.Count];
        for (var i = 0; i < loads.Length; i++)
        {
            loads[i] = snapshot[cores[i]].Raw;
        }

        CoreLoads = loads;

        // Memory: used of installed; the graph's top is the installed memory.
        var memoryUsed = catalog.FindFirst(SensorRole.MemoryUsed);
        var memoryTotal = catalog.FindFirst(SensorRole.MemoryTotal);
        var used = Value(snapshot, memoryUsed);
        var total = Value(snapshot, memoryTotal);
        var usedText = _formatter.Format(used, SensorUnit.Byte);
        var totalText = _formatter.Format(total, SensorUnit.Byte);
        MemorySensor = memoryUsed?.Id;
        MemoryValue = usedText.ToString();
        MemoryTotalText = "/ " + totalText;
        MemoryMaximum = total.IsAvailable ? total.Raw : double.NaN;
        // The card's top is the installed memory rounded up to a round binary size (62.8 GiB usable → 64 GiB), so the
        // gridline labels read "64 GiB" and "32 GiB".
        Set("memory", usedText,
            total.IsAvailable ? _formatter.FormatShare(used, total) + " in use" : SensorFormatter.NotAvailable,
            memoryUsed?.Id, null, known,
            total.IsAvailable ? GraphScale.NiceCeilingBinary(total.Raw, threeHalves: true) : double.NaN,
            total.IsAvailable ? " / " + totalText : "");

        // GPU: memory and temperature of the same GPU as the utilization, so two GPUs never mix.
        var gpu = MainGpu(snapshot);
        var gpuMemoryUsed = gpu is null ? null : catalog.FindFirst(gpu.Component, SensorRole.GpuMemoryUsed);
        var gpuMemoryTotal = gpu is null ? null : catalog.FindFirst(gpu.Component, SensorRole.GpuMemoryTotal);
        var gpuTemperature = gpu is null ? null : catalog.FindFirst(gpu.Component, SensorRole.GpuTemperature);
        var vram = ValueFormatter.FormatPair("", _formatter.Format(Value(snapshot, gpuMemoryUsed), SensorUnit.Byte),
            " / ", "", _formatter.Format(Value(snapshot, gpuMemoryTotal), SensorUnit.Byte)) + " VRAM";
        Set("gpu", _formatter.Format(Value(snapshot, gpu), SensorUnit.Percent),
            vram + Separator + _formatter.Format(Value(snapshot, gpuTemperature), SensorUnit.Celsius), gpu?.Id, null,
            known, 100);

        // Network: download is the headline and the main line, upload the thinner one.
        var receive = catalog.FindFirst(SensorRole.NetworkTotalReceiveRate);
        var send = catalog.FindFirst(SensorRole.NetworkTotalSendRate);
        var down = _formatter.FormatNetworkRate(Value(snapshot, receive));
        var up = _formatter.FormatNetworkRate(Value(snapshot, send));
        NetworkSensor = receive?.Id;
        NetworkValue = down.Number;
        NetworkUnit = down.Unit;
        Set("network", down, "↑ " + up + " up", receive?.Id, send?.Id, known);

        // Disk: the headline is read + write (unknown if either is); the lines are read and write.
        var read = catalog.FindFirst(SensorRole.DiskTotalReadRate);
        var write = catalog.FindFirst(SensorRole.DiskTotalWriteRate);
        var readValue = Value(snapshot, read);
        var writeValue = Value(snapshot, write);
        var diskTotal = readValue.IsAvailable && writeValue.IsAvailable
            ? new SensorValue(readValue.Raw + writeValue.Raw)
            : SensorValue.Unavailable;
        Set("disk", _formatter.Format(diskTotal, SensorUnit.BytePerSecond),
            ValueFormatter.FormatPair("read ", _formatter.Format(readValue, SensorUnit.BytePerSecond), Separator,
                "write ", _formatter.Format(writeValue, SensorUnit.BytePerSecond)),
            read?.Id ?? write?.Id, read is null ? null : write?.Id, known);
    }

    /// <summary>
    /// The GPU the card shows: of the GPUs reporting a load, the one with the most memory (the discrete card next to
    /// an integrated one), the first on a tie. Chosen once per catalog.
    /// </summary>
    private SensorDescriptor? MainGpu(SensorSnapshot snapshot)
    {
        var catalog = snapshot.Catalog;
        if (catalog.Version == _gpuCatalogVersion && snapshot.Sequence > 0)
        {
            return _gpu;
        }

        _gpuCatalogVersion = catalog.Version;
        _gpu = null;
        var most = double.NegativeInfinity;
        foreach (var candidate in catalog.FindAll(SensorRole.GpuUtilization))
        {
            var memory = catalog.FindFirst(candidate.Component, SensorRole.GpuMemoryTotal) is { } total &&
                snapshot[total] is { IsAvailable: true } value
                    ? value.Raw
                    : 0;
            if (catalog.TryGetComponent(candidate.Component, out var component) &&
                component.TryGetUInt64(ComponentProperties.DedicatedMemoryBytes, out var dedicated))
            {
                memory = Math.Max(memory, dedicated);
            }

            if (memory > most)
            {
                most = memory;
                _gpu = candidate;
            }
        }

        return _gpu;
    }

    private void Set(string key, FormattedValue value, string sub, SensorId? sensor, SensorId? secondary, bool known,
        double maximum = double.NaN, string suffix = "")
    {
        if (_cardsByKey.TryGetValue(key, out var card))
        {
            card.Set(value, sub, sensor, secondary, Now, known, maximum, suffix);
        }
    }

    private static SensorValue Value(SensorSnapshot snapshot, SensorDescriptor? sensor) =>
        sensor is null ? SensorValue.Unavailable : snapshot[sensor];

    private string FormatPercentValue(double value) => _formatter.Format(value, SensorUnit.Percent).ToString();

    private string FormatPercentAxisValue(double value) => _formatter.FormatAxis(value, SensorUnit.Percent);

    private string FormatMemoryValue(double value) => _formatter.Format(value, SensorUnit.Byte).ToString();

    private string FormatNetworkValue(double value) => _formatter.FormatNetworkRate(value).ToString();

    private string FormatDiskRateValue(double value) => _formatter.Format(value, SensorUnit.BytePerSecond).ToString();

    private string FormatMemoryAxisValue(double value) => _formatter.FormatAxis(value, SensorUnit.Byte);

    private string FormatNetworkAxisValue(double value) => _formatter.FormatNetworkAxis(value);

    private string FormatDiskRateAxisValue(double value) => _formatter.FormatAxis(value, SensorUnit.BytePerSecond);

    private double NetworkCeilingValue(double peak) => _formatter.NetworkScaleCeiling(peak);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.SampleArrived -= _samples.Request;
            _session.ProcessesUpdated -= _processes.Request;
            _session.SettingsChanged -= _settings.Request;
            _session.IncidentRecorded -= OnIncidentRecorded;
            Processes.SelectionChanged -= OnProcessSelectionChanged;
        }

        base.Dispose(disposing);
    }
}
