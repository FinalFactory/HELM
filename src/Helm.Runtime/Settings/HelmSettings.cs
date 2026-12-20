namespace Helm.Runtime.Settings;

/// <summary>
/// Everything a user can change (spec section 11: every default is a setting). Stored as one human-readable TOML file
/// that the UI edits and the user may edit by hand; the store reloads it on change. Plain mutable classes so the TOML
/// serializer can map them; treat a loaded instance as a value: change a <see cref="Clone"/> and save it.
/// </summary>
public sealed class HelmSettings
{
    /// <summary>File format version, for migrations.</summary>
    public int Version { get; set; } = 1;

    public CollectionSettings Collection { get; set; } = new();
    public ModuleSettings Modules { get; set; } = new();
    public HistorySettings History { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public AlertSettings Alerts { get; set; } = new();
    public DiagnosisSettings Diagnosis { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();

    /// <summary>Deep copy, so the UI can edit without touching the live settings until Apply.</summary>
    public HelmSettings Clone() => SettingsCloner.Clone(this);
}

/// <summary>How the collector runs (spec section 10).</summary>
public enum RunMode
{
    /// <summary>The collector runs only while the window is open. No history between sessions; zero cost when closed.</summary>
    WithUi,

    /// <summary>The collector starts at login and stops at logout.</summary>
    WithSession,

    /// <summary>The collector runs as a system service from boot.</summary>
    AlwaysOn,
}

public sealed class CollectionSettings
{
    public RunMode RunMode { get; set; } = RunMode.WithUi;

    /// <summary>Sample interval while a UI is connected, in milliseconds.</summary>
    public int FastIntervalMilliseconds { get; set; } = 1000;

    /// <summary>Sample interval in the background, in milliseconds.</summary>
    public int SlowIntervalMilliseconds { get; set; } = 10_000;

    /// <summary>How often the process list is read while a UI shows it, in milliseconds.</summary>
    public int ProcessIntervalMilliseconds { get; set; } = 2000;

    /// <summary>
    /// How often processes are read for background top-N history, in milliseconds. Reading every process is the
    /// collector's most expensive call (~25 ms CPU on Windows with ~750 processes), so the default keeps it under the
    /// background CPU budget.
    /// </summary>
    public int BackgroundProcessIntervalMilliseconds { get; set; } = 30_000;

    /// <summary>Keep per-process history in the background for processes above the threshold (top-N).</summary>
    public bool PerProcessHistory { get; set; } = true;

    /// <summary>CPU share (percent of the machine) above which a process is kept in background history.</summary>
    public double PerProcessHistoryThresholdPercent { get; set; } = 5;

    /// <summary>At most this many processes per sample in background history.</summary>
    public int PerProcessHistoryTopN { get; set; } = 10;

    /// <summary>Collector budget: average CPU share of one core; above it the collector slows its own sampling.</summary>
    public double CpuBudgetPercent { get; set; } = 0.1;

    /// <summary>Collector budget: private memory in MiB.</summary>
    public int MemoryBudgetMegabytes { get; set; } = 64;

    /// <summary>
    /// Record network activity (Analyze → Network): which applications talk to which remote endpoints, kept as a
    /// connection log, and each application's traffic over time where the platform measures it.
    /// </summary>
    public bool NetworkActivity { get; set; } = true;

    /// <summary>
    /// How often connections are listed for the network activity in the background (no window open), in
    /// milliseconds; default 30 s (slowed further by the collector's budget governor). While a window is open they are
    /// listed every 2 s (or at this interval when it is shorter).
    /// </summary>
    public int NetworkActivityIntervalMilliseconds { get; set; } = 30_000;
}

/// <summary>Which modules are loaded (Settings → Modules). Ids not listed use the module's default.</summary>
public sealed class ModuleSettings
{
    /// <summary>Module id → enabled.</summary>
    public Dictionary<string, bool> Enabled { get; set; } = [];

    public bool IsEnabled(string moduleId, bool defaultEnabled) =>
        Enabled.TryGetValue(moduleId, out var enabled) ? enabled : defaultEnabled;
}

public sealed class HistorySettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Tier 0: resolution in seconds and bucket count (default 1 s × 600 = 10 min).</summary>
    public int Tier0ResolutionSeconds { get; set; } = 1;

    public int Tier0Buckets { get; set; } = 600;

    /// <summary>Tier 1 (default 10 s × 720 = 2 h).</summary>
    public int Tier1ResolutionSeconds { get; set; } = 10;

    public int Tier1Buckets { get; set; } = 720;

    /// <summary>Tier 2 (default 2 min × 720 = 24 h).</summary>
    public int Tier2ResolutionSeconds { get; set; } = 120;

    public int Tier2Buckets { get; set; } = 720;

    /// <summary>
    /// Size of the history file in MiB. The store is fixed-size and never grows past it; 32 MiB keeps ~800 sensors
    /// at the default tiers (~40 KiB per sensor).
    /// </summary>
    public int MaxDiskMegabytes { get; set; } = 32;

    /// <summary>History directory, or empty for the platform default (next to the settings file).</summary>
    public string Directory { get; set; } = "";

    /// <summary>
    /// Size of the per-process history file (<c>process-history.bin</c>, next to the sensor history) in MiB. Fixed-size
    /// like the sensor history; 8 MiB keeps about 140 applications at the default tiers. Takes effect after a restart.
    /// </summary>
    public int ProcessHistoryMegabytes { get; set; } = 8;
}

public enum Density
{
    Comfortable,
    Compact,
}

public enum NetworkUnit
{
    BitsPerSecond,
    BytesPerSecond,
}

public enum TemperatureUnit
{
    Celsius,
    Fahrenheit,
}

public sealed class DisplaySettings
{
    /// <summary>Knee of the non-linear time axis in seconds (spec section 5: t0).</summary>
    public double TimeAxisKneeSeconds { get; set; } = 30;

    /// <summary>Total span of the time axis in hours (spec section 5: T).</summary>
    public double TimeAxisSpanHours { get; set; } = 24;

    /// <summary>Graphs start in logarithmic time; the toggle switches each graph.</summary>
    public bool LogarithmicTimeByDefault { get; set; } = true;

    /// <summary>Accent colour (selection, focus, "now"), #RRGGBB.</summary>
    public string Accent { get; set; } = "#4FD1E0";

    /// <summary>Per-metric colour overrides, metric key ("cpu", "memory", "gpu", "network", "disk") → #RRGGBB.</summary>
    public Dictionary<string, string> MetricColors { get; set; } = [];

    public Density Density { get; set; } = Density.Comfortable;

    public NetworkUnit NetworkUnit { get; set; } = NetworkUnit.BitsPerSecond;

    public TemperatureUnit TemperatureUnit { get; set; } = TemperatureUnit.Celsius;

    /// <summary>Vitals tiles on the Overview, in order.</summary>
    public List<string> OverviewTiles { get; set; } = ["cpu", "memory", "gpu", "network", "disk"];

    /// <summary>Visible process list columns, in order.</summary>
    public List<string> ProcessColumns { get; set; } = ["name", "pid", "cpu", "memory"];

    /// <summary>Group processes of the same application into one row.</summary>
    public bool GroupProcesses { get; set; } = true;

    /// <summary>Values of <see cref="HistorySpan"/>: one hour, one day, everything the history retains.</summary>
    public static IReadOnlyList<string> HistorySpans { get; } = ["1h", "24h", "max"];

    /// <summary>Sensor ids shown on the History page, in order; empty shows the page's defaults.</summary>
    public List<string> HistorySensors { get; set; } = [];

    /// <summary>Time span of the History page: one of <see cref="HistorySpans"/>.</summary>
    public string HistorySpan { get; set; } = "24h";

    /// <summary>The History page starts with logarithmic time.</summary>
    public bool HistoryLogarithmic { get; set; } = true;

    /// <summary>Values of <see cref="Renderer"/>: software rendering on the CPU, or the GPU (ANGLE/OpenGL/Metal).</summary>
    public static IReadOnlyList<string> Renderers { get; } = ["cpu", "gpu"];

    /// <summary>
    /// How the window is drawn: one of <see cref="Renderers"/>. "cpu" (default) is software rendering, which keeps
    /// the GPU asleep and costs least for mostly static pages; "gpu" uses hardware acceleration. The app reads it at
    /// start, so a change takes effect after HELM restarts.
    /// </summary>
    public string Renderer { get; set; } = "cpu";
}

public enum AlertCondition
{
    Above,
    Below,
}

/// <summary>How urgent an alert is; the UI colours it (warning amber, critical red).</summary>
public enum AlertSeverity
{
    Warning,
    Critical,
}

/// <summary>"Sensor above/below threshold for at least duration", for example "CPU over 90 % for 60 s".</summary>
public sealed class AlertRule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Sensor id (<c>cpu/utilization</c>) or a role name prefixed with <c>role:</c> (<c>role:GpuTemperature</c>).</summary>
    public string Sensor { get; set; } = "";

    public AlertCondition Condition { get; set; } = AlertCondition.Above;

    /// <summary>Threshold in the sensor's canonical unit.</summary>
    public double Threshold { get; set; }

    public int DurationSeconds { get; set; } = 60;

    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
}

public sealed class AlertSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Show desktop notifications (in addition to the in-app list).</summary>
    public bool DesktopNotifications { get; set; } = true;

    public List<AlertRule> Rules { get; set; } = [];
}

public enum TracingMode
{
    Off,
    OnDemand,
    AlwaysOnRingBuffer,
}

/// <summary>Stall diagnosis (spec section 12).</summary>
public sealed class DiagnosisSettings
{
    public TracingMode Tracing { get; set; } = TracingMode.OnDemand;

    /// <summary>A window that does not answer for this long is a hang incident, in milliseconds.</summary>
    public int HangThresholdMilliseconds { get; set; } = 500;

    /// <summary>How much data before a trigger an incident keeps, in seconds.</summary>
    public int IncidentWindowSeconds { get; set; } = 30;
}

/// <summary>Optional GitHub Releases update checks (off by default: HELM never phones home unless opted in).</summary>
public sealed class UpdateSettings
{
    /// <summary>Check GitHub Releases once on startup and show a quiet status-bar indicator when a newer build exists.</summary>
    public bool CheckOnStartup { get; set; }

    /// <summary>Include pre-release tags (such as <c>v0.2.0-beta.1</c>) when checking for updates.</summary>
    public bool IncludePrereleases { get; set; }
}
