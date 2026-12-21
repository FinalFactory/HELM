using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Helm.App.Updates;
using Helm.Ipc.CollectorService;
using Helm.Runtime;

namespace Helm.App.ViewModels.Settings;

/// <summary>
/// Settings → About → Updates: opt-in GitHub Releases update checker and one-click downloader/installer for Windows
/// (x64 zip), Linux (AppImage or tar.gz), and macOS (arm64 tar.gz). Never connects to the network unless the user
/// clicks Check or enables <c>updates.check_on_startup</c>.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject, IDisposable
{
    private readonly IHelmSession _session;
    private readonly IAppUpdater _updater;
    private readonly ICollectorServiceManager? _serviceManager;
    private readonly string _currentVersion;
    private readonly Action<Action> _post;
    private readonly Action<Action> _background;
    private readonly Action<string> _openUrl;
    private CancellationTokenSource? _activeOperation;
    private GitHubReleaseInfo? _availableRelease;
    private ReleaseAsset? _availableAsset;
    private CollectorInstallScope? _outdatedScope;
    private bool _loadingSettings;
    private bool _disposed;

    public UpdatesViewModel(
        IHelmSession session,
        IAppUpdater updater,
        string currentVersion,
        Action<Action>? post = null,
        Action<string>? openUrl = null,
        UpdateCheckResult? initialResult = null,
        ICollectorServiceManager? serviceManager = null,
        Action<Action>? background = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(updater);
        _session = session;
        _updater = updater;
        _serviceManager = serviceManager;
        _currentVersion = currentVersion;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));
        _background = background ?? (action => Task.Run(action));
        _openUrl = openUrl ?? OpenBrowser;

        PackageKindText = FormatPackageKind(updater.PackageKind);
        SyncSettings();
        RefreshCollectorStatus();

        if (initialResult is not null)
        {
            ApplyCheckResult(initialResult);
        }
        else
        {
            StatusBadge = "MANUAL";
            StatusMessage = "Not checked yet. HELM contacts GitHub Releases only when you click Check or enable startup checks.";
        }
    }

    /// <summary>Raised when a newer release is discovered (tag name) or cleared (null).</summary>
    public event Action<string?>? UpdateAvailableChanged;

    /// <summary>Raised when an installed background collector becomes outdated or up to date.</summary>
    public event Action<CollectorInstallScope?>? OutdatedCollectorChanged;

    /// <summary>Raised after updating the installed collector from this panel so Settings → Collection refreshes.</summary>
    public event Action? CollectorUpdated;

    public string PackageKindText { get; }

    [ObservableProperty]
    public partial string StatusBadge { get; private set; } = "MANUAL";

    [ObservableProperty]
    public partial bool IsBadgeAccent { get; private set; }

    [ObservableProperty]
    public partial bool IsBadgeWarn { get; private set; }

    [ObservableProperty]
    public partial string StatusMessage { get; private set; } = "";

    [ObservableProperty]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheck), nameof(CanInstall))]
    public partial bool IsBusy { get; private set; }

    public bool CanCheck => !IsBusy;

    public bool CanInstall => !IsBusy && ShowInstall;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    public partial bool ShowInstall { get; private set; }

    [ObservableProperty]
    public partial string InstallButtonText { get; private set; } = "Download & install";

    [ObservableProperty]
    public partial bool ShowOpenRelease { get; private set; }

    [ObservableProperty]
    public partial bool IsDownloading { get; private set; }

    [ObservableProperty]
    public partial double DownloadPercent { get; private set; }

    [ObservableProperty]
    public partial string DownloadProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial bool CheckOnStartup { get; set; }

    [ObservableProperty]
    public partial bool IncludePrereleases { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpdateCollector))]
    public partial bool HasOutdatedCollector { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpdateCollector))]
    public partial bool IsUpdatingCollector { get; private set; }

    public bool CanUpdateCollector => HasOutdatedCollector && !IsUpdatingCollector && !IsBusy;

    [ObservableProperty]
    public partial string OutdatedCollectorText { get; private set; } = "";

    [ObservableProperty]
    public partial string UpdateCollectorButtonText { get; private set; } = "Update collector service";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollectorUpdateMessage))]
    public partial string? CollectorUpdateMessage { get; private set; }

    public bool HasCollectorUpdateMessage => !string.IsNullOrWhiteSpace(CollectorUpdateMessage);

    [ObservableProperty]
    public partial bool CollectorUpdateFailed { get; private set; }

    /// <summary>Checks whether an installed background collector is older than the bundled binary.</summary>
    public void RefreshCollectorStatus()
    {
        if (_serviceManager is null || _serviceManager.BundledExecutable is null || IsUpdatingCollector)
        {
            SetOutdatedCollector(null);
            return;
        }

        var system = _serviceManager.GetStatus(CollectorInstallScope.System);
        if (system.IsInstalled && system.IsOutdated && system.CanManage)
        {
            SetOutdatedCollector(CollectorInstallScope.System);
            return;
        }

        var session = _serviceManager.GetStatus(CollectorInstallScope.Session);
        if (session.IsInstalled && session.IsOutdated && session.CanManage)
        {
            SetOutdatedCollector(CollectorInstallScope.Session);
            return;
        }

        SetOutdatedCollector(null);
    }

    private void SetOutdatedCollector(CollectorInstallScope? scope)
    {
        _outdatedScope = scope;
        HasOutdatedCollector = scope is not null;
        if (scope == CollectorInstallScope.System)
        {
            OutdatedCollectorText = "The installed system service is older than this HELM build.";
            UpdateCollectorButtonText = "Update system service";
        }
        else if (scope == CollectorInstallScope.Session)
        {
            OutdatedCollectorText = "The installed login autostart collector is older than this HELM build.";
            UpdateCollectorButtonText = "Update login autostart";
        }
        else
        {
            OutdatedCollectorText = "";
        }

        OutdatedCollectorChanged?.Invoke(scope);
    }

    [RelayCommand]
    public void UpdateCollector()
    {
        if (_serviceManager is null || _outdatedScope is not { } scope || IsUpdatingCollector || IsBusy || _disposed)
        {
            return;
        }

        IsUpdatingCollector = true;
        CollectorUpdateFailed = false;
        var noun = scope == CollectorInstallScope.System ? "system service" : "login autostart";
        var prompt = scope == CollectorInstallScope.System ? " (confirm administrator prompt if asked)" : "";
        CollectorUpdateMessage = $"Updating {noun}…{prompt}";

        _background(() =>
        {
            var current = _serviceManager.GetStatus(scope);
            var result = _serviceManager.Run(scope, CollectorServiceAction.Update, current.AcceptsChanges);
            _post(() =>
            {
                if (_disposed)
                {
                    return;
                }

                IsUpdatingCollector = false;
                CollectorUpdateFailed = !result.Succeeded && !result.Cancelled;
                CollectorUpdateMessage = result.Message;
                RefreshCollectorStatus();
                if (result.Succeeded)
                {
                    CollectorUpdated?.Invoke();
                }
            });
        });
    }

    /// <summary>Re-reads the two opt-in toggles from session settings (e.g. if settings.toml changed on disk).</summary>
    public void SyncSettings()
    {
        _loadingSettings = true;
        try
        {
            var updates = _session.Settings.Updates;
            CheckOnStartup = updates.CheckOnStartup;
            IncludePrereleases = updates.IncludePrereleases;
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    partial void OnCheckOnStartupChanged(bool value)
    {
        if (_loadingSettings)
        {
            return;
        }

        SaveUpdateSettings(checkOnStartup: value, includePrereleases: IncludePrereleases);
    }

    partial void OnIncludePrereleasesChanged(bool value)
    {
        if (_loadingSettings)
        {
            return;
        }

        SaveUpdateSettings(checkOnStartup: CheckOnStartup, includePrereleases: value);
    }

    [RelayCommand]
    public async Task CheckAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        var cts = ReplaceCancellation();
        IsBusy = true;
        HasError = false;
        IsBadgeAccent = false;
        IsBadgeWarn = false;
        StatusBadge = "CHECKING…";
        StatusMessage = $"Checking {_updater.RepositoryUrl}…";

        try
        {
            var result = await _updater.CheckAsync(_currentVersion, IncludePrereleases, cts.Token).ConfigureAwait(false);
            _post(() =>
            {
                if (_disposed)
                {
                    return;
                }

                IsBusy = false;
                ApplyCheckResult(result);
            });
        }
        catch (OperationCanceledException)
        {
            _post(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            });
        }
    }

    [RelayCommand]
    public async Task InstallAsync()
    {
        if (IsBusy || _disposed || _availableRelease is not { } release || _availableAsset is not { } asset)
        {
            return;
        }

        var cts = ReplaceCancellation();
        IsBusy = true;
        HasError = false;
        IsDownloading = true;
        DownloadPercent = 0;
        DownloadProgressText = $"Downloading {asset.Name}…";
        StatusBadge = "DOWNLOADING…";
        StatusMessage = $"Downloading {asset.Name} from GitHub Releases…";

        var progress = new Progress<UpdateDownloadProgress>(p => _post(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (p.Fraction is { } fraction)
            {
                DownloadPercent = fraction * 100.0;
                DownloadProgressText = string.Create(CultureInfo.InvariantCulture,
                    $"{p.BytesReceived / (1024.0 * 1024.0):0.0} / {p.TotalBytes!.Value / (1024.0 * 1024.0):0.0} MiB ({DownloadPercent:0} %)");
            }
            else
            {
                DownloadProgressText = string.Create(CultureInfo.InvariantCulture,
                    $"{p.BytesReceived / (1024.0 * 1024.0):0.0} MiB downloaded…");
            }
        }));

        var result = await _updater.DownloadAndInstallAsync(release, asset, progress, cts.Token).ConfigureAwait(false);
        _post(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsDownloading = false;
            IsBusy = false;
            HasError = !result.Succeeded && !result.Cancelled;
            StatusMessage = result.Message;
            if (result.Succeeded)
            {
                StatusBadge = result.Restarting ? "RESTARTING…" : "UPDATED";
                IsBadgeAccent = true;
                IsBadgeWarn = false;
                ShowInstall = false;
                UpdateAvailableChanged?.Invoke(null);
            }
            else if (result.Cancelled)
            {
                StatusBadge = "UPDATE AVAILABLE";
                IsBadgeAccent = true;
                IsBadgeWarn = false;
            }
            else
            {
                StatusBadge = "FAILED";
                IsBadgeAccent = false;
                IsBadgeWarn = true;
            }
        });
    }

    [RelayCommand]
    private void OpenRelease()
    {
        var url = _availableRelease?.HtmlUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = _updater.RepositoryUrl;
        }

        _openUrl(url);
    }

    /// <summary>Applies a check result (from a startup check or manual click) to the panel state.</summary>
    public void ApplyCheckResult(UpdateCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _availableRelease = result.UpdateAvailable ? result.Release : null;
        _availableAsset = result.UpdateAvailable ? result.Asset : null;
        HasError = !result.Succeeded;
        StatusMessage = result.Message;
        ShowOpenRelease = result.Release is not null || !result.Succeeded;

        if (!result.Succeeded)
        {
            StatusBadge = "UNAVAILABLE";
            IsBadgeAccent = false;
            IsBadgeWarn = true;
            ShowInstall = false;
            return;
        }

        if (result.UpdateAvailable && result.Release is not null)
        {
            StatusBadge = "UPDATE AVAILABLE";
            IsBadgeAccent = true;
            IsBadgeWarn = false;
            ShowInstall = result.Asset is not null;
            InstallButtonText = $"Download & install {result.Release.TagName}";
            if (ShowInstall && HasInstalledCollector())
            {
                StatusMessage = result.Message + " Any installed background collector will update automatically after restart.";
            }

            UpdateAvailableChanged?.Invoke(result.Release.TagName);
            return;
        }

        StatusBadge = "UP TO DATE";
        IsBadgeAccent = false;
        IsBadgeWarn = false;
        ShowInstall = false;
        UpdateAvailableChanged?.Invoke(null);
    }

    private bool HasInstalledCollector() => _serviceManager is not null &&
        (_serviceManager.GetStatus(CollectorInstallScope.System).IsInstalled ||
         _serviceManager.GetStatus(CollectorInstallScope.Session).IsInstalled);

    private void SaveUpdateSettings(bool checkOnStartup, bool includePrereleases)
    {
        var next = _session.Settings;
        if (next.Updates.CheckOnStartup == checkOnStartup && next.Updates.IncludePrereleases == includePrereleases)
        {
            return;
        }

        next.Updates.CheckOnStartup = checkOnStartup;
        next.Updates.IncludePrereleases = includePrereleases;
        _session.ApplySettings(next);
    }

    private CancellationTokenSource ReplaceCancellation()
    {
        _activeOperation?.Cancel();
        _activeOperation?.Dispose();
        _activeOperation = new CancellationTokenSource();
        return _activeOperation;
    }

    private static string FormatPackageKind(UpdatePackageKind kind) => kind switch
    {
        UpdatePackageKind.WindowsZip => "Windows x64 (zip)",
        UpdatePackageKind.LinuxAppImage => "Linux x86_64 (AppImage)",
        UpdatePackageKind.LinuxTarball => "Linux x64 (tar.gz)",
        UpdatePackageKind.MacOsTarball => "macOS Apple Silicon (tar.gz)",
        _ => "Manual download",
    };

    private static void OpenBrowser(string url)
    {
        if (!ReleaseAssetSelector.IsTrustedDownloadUrl(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No default browser available.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activeOperation?.Cancel();
        _activeOperation?.Dispose();
    }
}
