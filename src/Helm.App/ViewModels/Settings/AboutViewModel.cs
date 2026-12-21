using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Formatting;
using Helm.App.Updates;
using Helm.Core.Sensors;
using Helm.Ipc.CollectorService;
using Helm.Runtime;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// Settings → About: version, platform, collector, what the collector costs (spec section 10, self-accounting,
/// refreshed every few seconds while visible), platform messages, and the third-party notices.
/// </summary>
public sealed partial class AboutViewModel : ObservableObject
{
    /// <summary>How often the resource usage is read while the section is visible.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(3);

    private readonly IHelmSession _session;
    private readonly Func<string> _loadNotices;
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;

    /// <param name="session">Data source.</param>
    /// <param name="loadNotices">Reads the third-party notices text; null reads THIRD-PARTY-NOTICES.md next to the app.</param>
    /// <param name="updater">GitHub Releases updater; null creates the default updater for <c>FinalFactory/HELM</c>.</param>
    /// <param name="post">Marshals async update callbacks to the UI thread.</param>
    /// <param name="initialUpdateResult">Result of an optional startup check, if already completed.</param>
    public AboutViewModel(IHelmSession session, Func<string>? loadNotices = null, IAppUpdater? updater = null,
        Action<Action>? post = null, UpdateCheckResult? initialUpdateResult = null,
        ICollectorServiceManager? serviceManager = null, Action<Action>? background = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _loadNotices = loadNotices ?? LoadNoticesFile;
        Version = AppVersion();
        Updates = new UpdatesViewModel(session, updater ?? new AppUpdater(), Version, post,
            initialResult: initialUpdateResult, serviceManager: serviceManager, background: background);
        var host = session.Host;
        Platform = host is null
            ? session.PlatformName
            : session.PlatformName + " · " + host.OsName + " " + host.OsVersion;
        HostName = host?.HostName ?? SensorFormatter.NotAvailable;
        Diagnostics = session.Diagnostics;
        Refresh();
    }

    public string Version { get; }

    public UpdatesViewModel Updates { get; }

    /// <summary>"windows · Windows 11 Pro 10.0.26200".</summary>
    public string Platform { get; }

    public string HostName { get; }

    [ObservableProperty]
    public partial string Collector { get; private set; } = "";

    [ObservableProperty]
    public partial string CpuText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string MemoryText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string WorkingSetText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string HistoryFileText { get; private set; } = SensorFormatter.NotAvailable;

    [ObservableProperty]
    public partial string TickText { get; private set; } = SensorFormatter.NotAvailable;

    /// <summary>Platform and module messages: what is missing and why.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiagnostics))]
    public partial IReadOnlyList<string> Diagnostics { get; private set; }

    public bool HasDiagnostics => Diagnostics.Count > 0;

    [ObservableProperty]
    public partial bool IsNoticesOpen { get; private set; }

    [ObservableProperty]
    public partial string NoticesText { get; private set; } = "";

    /// <summary>How often the usage was read; tests use it to prove the throttle.</summary>
    public int RefreshCount { get; private set; }

    /// <summary>Reads the usage when <see cref="RefreshInterval"/> has passed since the last read (sample time).</summary>
    public void RefreshIfDue(DateTimeOffset now)
    {
        if (now - _lastRefresh >= RefreshInterval || now < _lastRefresh)
        {
            _lastRefresh = now;
            Refresh();
        }
    }

    public void Refresh()
    {
        RefreshCount++;
        Collector = ValueFormatter.FormatCollector(_session.Collector);
        var usage = _session.GetResourceUsage();
        var formatter = ValueFormatter.Default;
        CpuText = formatter.FormatSmallPercent(usage.CpuPercentOfOneCore) + " of one core";
        MemoryText = Bytes(formatter, usage.PrivateBytes) + " private";
        WorkingSetText = Bytes(formatter, usage.WorkingSetBytes) + " resident";
        HistoryFileText = Bytes(formatter, usage.HistoryFileBytes);
        TickText = usage.AverageTick > TimeSpan.Zero
            ? ValueFormatter.FormatDuration(usage.AverageTick) + " per sample"
            : SensorFormatter.NotAvailable;
        Diagnostics = _session.Diagnostics;
        Updates.SyncSettings();
        Updates.RefreshCollectorStatus();
    }

    [RelayCommand]
    private void OpenNotices()
    {
        NoticesText = _loadNotices();
        IsNoticesOpen = true;
    }

    [RelayCommand]
    private void CloseNotices() => IsNoticesOpen = false;

    /// <summary>Zero means "not measured" for these counters (a demo session, or history off): a dash, never "0 B".</summary>
    private static string Bytes(ValueFormatter formatter, ulong bytes) =>
        bytes == 0 ? SensorFormatter.NotAvailable : formatter.Format(bytes, SensorUnit.Byte).ToString();

    internal static string AppVersion()
    {
        var assembly = typeof(AboutViewModel).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informational))
        {
            // Strip the source revision ("1.0.0+abc123…") to keep it readable.
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version?.ToString() ?? SensorFormatter.NotAvailable;
    }

    private static string LoadNoticesFile()
    {
        const string FileName = "THIRD-PARTY-NOTICES.md";
        var path = Path.Combine(AppContext.BaseDirectory, FileName);
        try
        {
            return File.Exists(path)
                ? File.ReadAllText(path)
                : $"{FileName} was not found next to the application ({AppContext.BaseDirectory}). The font licences " +
                  "(SIL OFL 1.1) are in Assets/Fonts.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{FileName} could not be read: {ex.Message}";
        }
    }
}
