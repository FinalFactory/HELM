using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Helm.App.Services;
using Helm.Ipc.CollectorService;

namespace Helm.App.Updates;

/// <summary>
/// Checks GitHub Releases, downloads and SHA-256-verifies the platform asset, and applies the update cleanly:
/// <list type="bullet">
/// <item><b>Linux AppImage:</b> atomic rename over <c>$APPIMAGE</c> (<c>chmod 0755</c>), then relaunch.</item>
/// <item><b>Linux / macOS tarball:</b> safe <c>TarReader</c> extraction, detached <c>/bin/sh</c> swap helper after exit, relaunch.</item>
/// <item><b>Windows zip:</b> safe <c>ZipFile</c> extraction, hidden PowerShell swap helper after exit (elevating only if the install folder is not writable), relaunch.</item>
/// </list>
/// </summary>
public sealed class AppUpdater : IAppUpdater
{
    private const int ErrorCancelled = 1223;

    private readonly IGitHubReleaseClient _client;
    private readonly UpdatePackageKind _packageKind;
    private readonly Func<Action, bool> _shutdownAndLaunch;

    public AppUpdater(
        IGitHubReleaseClient? client = null,
        UpdatePackageKind? packageKind = null,
        Func<Action, bool>? shutdownAndLaunch = null)
    {
        _client = client ?? new GitHubReleaseClient();
        _packageKind = packageKind ?? ReleaseAssetSelector.DetectCurrentPackageKind();
        _shutdownAndLaunch = shutdownAndLaunch ?? ShutdownDesktop;
    }

    public string RepositoryUrl => $"https://github.com/{_client.Repository}/releases";

    public UpdatePackageKind PackageKind => _packageKind;

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, bool includePrereleases,
        CancellationToken cancellationToken)
    {
        if (!SemanticVersion.TryParse(currentVersion, out var current))
        {
            return new UpdateCheckResult(false, false, currentVersion, null, null, _packageKind,
                $"Could not parse current version '{currentVersion}'.");
        }

        try
        {
            var latest = await _client.GetLatestReleaseAsync(includePrereleases, cancellationToken).ConfigureAwait(false);
            if (latest is null)
            {
                return new UpdateCheckResult(true, false, currentVersion, null, null, _packageKind,
                    "No published releases found on GitHub yet.");
            }

            if (latest.Version <= current)
            {
                return new UpdateCheckResult(true, false, currentVersion, latest, null, _packageKind,
                    $"HELM {current} is up to date (latest release: {latest.TagName}).");
            }

            var asset = ReleaseAssetSelector.SelectAsset(latest.Assets, _packageKind);
            if (asset is null)
            {
                var expected = ReleaseAssetSelector.ExpectedAssetName(_packageKind) ?? "this platform";
                return new UpdateCheckResult(true, true, currentVersion, latest, null, _packageKind,
                    $"Update {latest.TagName} is available on GitHub, but no matching asset ({expected}) was attached.");
            }

            return new UpdateCheckResult(true, true, currentVersion, latest, asset, _packageKind,
                $"HELM {latest.TagName} is available ({FormatMegabytes(asset.SizeBytes)}).");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(false, false, currentVersion, null, null, _packageKind,
                "Update check was cancelled.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            return new UpdateCheckResult(false, false, currentVersion, null, null, _packageKind,
                $"Could not reach GitHub Releases: {ex.Message}");
        }
    }

    public async Task<UpdateInstallResult> DownloadAndInstallAsync(GitHubReleaseInfo release, ReleaseAsset asset,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(asset);

        if (_packageKind == UpdatePackageKind.Unsupported)
        {
            return new UpdateInstallResult(false, "Automatic updates are not supported on this platform/architecture.");
        }

        if (IsRunningUnderDotnetHost())
        {
            return new UpdateInstallResult(false,
                "Self-update only applies to published HELM builds (currently running under 'dotnet').");
        }

        if (!ReleaseAssetSelector.IsTrustedDownloadUrl(asset.DownloadUrl))
        {
            return new UpdateInstallResult(false, "The release download URL is not on a trusted GitHub host.");
        }

        var stagingRoot = Path.Combine(Path.GetTempPath(), "helm-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        var downloadPath = Path.Combine(stagingRoot, asset.Name);

        try
        {
            // 1. Download expected checksum first (if published alongside the release).
            string? expectedHash = null;
            if (ReleaseAssetSelector.FindChecksumsAsset(release.Assets) is { } checksumAsset)
            {
                var text = await _client.DownloadTextAsync(checksumAsset.DownloadUrl, cancellationToken).ConfigureAwait(false);
                expectedHash = ReleaseAssetSelector.ParseChecksumFor(text, asset.Name);
            }

            // 2. Download the release artifact with progress.
            await _client.DownloadFileAsync(asset.DownloadUrl, downloadPath, progress, cancellationToken)
                .ConfigureAwait(false);

            // 3. Verify SHA-256 checksum when SHA256SUMS.txt listed this asset.
            if (expectedHash is not null)
            {
                var actualHash = ComputeSha256Hex(downloadPath);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(stagingRoot);
                    return new UpdateInstallResult(false,
                        $"Checksum verification failed for {asset.Name}; the downloaded file was discarded.");
                }
            }

            // 4. Apply according to package format.
            return _packageKind switch
            {
                UpdatePackageKind.LinuxAppImage => ApplyLinuxAppImage(downloadPath, stagingRoot),
                UpdatePackageKind.WindowsZip => ApplyWindowsZip(downloadPath, stagingRoot),
                UpdatePackageKind.LinuxTarball or UpdatePackageKind.MacOsTarball => ApplyUnixTarball(downloadPath, stagingRoot),
                _ => new UpdateInstallResult(false, "Unsupported package format."),
            };
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, "Update download was cancelled.", Cancelled: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
            InvalidDataException or Win32Exception or InvalidOperationException)
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, $"Update failed: {ex.Message}");
        }
    }

    /// <summary>Extracts a zip archive safely, rejecting any entry that escapes <paramref name="destinationDirectory"/>.</summary>
    public static void ExtractZipSafely(string zipPath, string destinationDirectory)
    {
        var fullDest = Path.GetFullPath(destinationDirectory);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
        {
            fullDest += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var combined = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!combined.StartsWith(fullDest, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes the extraction directory.");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(combined);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(combined)!);
            entry.ExtractToFile(combined, overwrite: true);
        }
    }

    /// <summary>Extracts a .tar.gz archive safely, rejecting path traversal and non-file/non-directory entries.</summary>
    public static void ExtractTarGzSafely(string tarGzPath, string destinationDirectory)
    {
        var fullDest = Path.GetFullPath(destinationDirectory);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
        {
            fullDest += Path.DirectorySeparatorChar;
        }

        using var file = File.OpenRead(tarGzPath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (reader.GetNextEntry() is { } entry)
        {
            var name = entry.Name;
            while (name.StartsWith("./", StringComparison.Ordinal))
            {
                name = name[2..];
            }

            if (string.IsNullOrEmpty(name) || name == ".")
            {
                continue;
            }

            if (Path.IsPathRooted(name) || name.StartsWith('/') || name.StartsWith('\\'))
            {
                throw new InvalidDataException($"Archive entry '{entry.Name}' uses an absolute path.");
            }

            var combined = Path.GetFullPath(Path.Combine(fullDest, name));
            if (!combined.StartsWith(fullDest, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Archive entry '{entry.Name}' escapes the extraction directory.");
            }

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(combined);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(combined)!);
                entry.ExtractToFile(combined, overwrite: true);
            }
        }
    }

    public static string ComputeSha256Hex(string filePath)
    {
        Span<byte> hash = stackalloc byte[32];
        using (var stream = File.OpenRead(filePath))
        {
            SHA256.HashData(stream, hash);
        }

        return Convert.ToHexStringLower(hash);
    }

    private UpdateInstallResult ApplyLinuxAppImage(string downloadedAppImage, string stagingRoot)
    {
        var appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
        if (string.IsNullOrWhiteSpace(appImagePath) || !File.Exists(appImagePath))
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, "Could not locate the running AppImage file ($APPIMAGE).");
        }

        var dir = Path.GetDirectoryName(appImagePath)!;
        var stagedBeside = Path.Combine(dir, "." + Path.GetFileName(appImagePath) + ".new");
        File.Copy(downloadedAppImage, stagedBeside, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(stagedBeside, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        // Atomic POSIX rename replaces the AppImage while the old inode stays mapped until this process exits.
        File.Move(stagedBeside, appImagePath, overwrite: true);
        TryDeleteDirectory(stagingRoot);

        var args = BuildRelaunchArguments(CurrentAppArguments());
        if (!_shutdownAndLaunch(() => LaunchExecutable(appImagePath, args)))
        {
            return new UpdateInstallResult(true, "AppImage updated. Close and reopen HELM to run the new version.");
        }

        return new UpdateInstallResult(true, "AppImage updated. Restarting HELM (any installed collector will update next)…", Restarting: true);
    }

    private UpdateInstallResult ApplyWindowsZip(string zipPath, string stagingRoot)
    {
        var extractDir = Path.Combine(stagingRoot, "stage");
        Directory.CreateDirectory(extractDir);
        ExtractZipSafely(zipPath, extractDir);

        var stagedExe = Path.Combine(extractDir, "helm.exe");
        if (!File.Exists(stagedExe))
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, "The downloaded archive does not contain helm.exe.");
        }

        var installDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var targetExe = Path.Combine(installDir, "helm.exe");
        var needsElevation = !IsDirectoryWritable(installDir) && !Environment.IsPrivilegedProcess;
        var scriptPath = Path.Combine(stagingRoot, "apply-update.ps1");
        var relaunchArgs = BuildRelaunchArguments(CurrentAppArguments());

        File.WriteAllText(scriptPath, BuildWindowsSwapScript(Environment.ProcessId, extractDir, installDir,
            targetExe, stagingRoot, relaunchArgs), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        try
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                Arguments = string.Join(' ', new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", scriptPath }
                    .Select(CollectorBinaryCheck.QuoteWindowsArgument)),
                UseShellExecute = needsElevation,
                CreateNoWindow = !needsElevation,
                WindowStyle = ProcessWindowStyle.Hidden,
                Verb = needsElevation ? "runas" : "",
            };
            using var helper = Process.Start(start);
            if (helper is null)
            {
                TryDeleteDirectory(stagingRoot);
                return new UpdateInstallResult(false, "Could not start the Windows update helper.");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, "Administrator permission was cancelled.", Cancelled: true);
        }

        _shutdownAndLaunch(static () => { });
        return new UpdateInstallResult(true, "Installing update and restarting HELM (any installed collector will update next)…", Restarting: true);
    }

    private UpdateInstallResult ApplyUnixTarball(string tarGzPath, string stagingRoot)
    {
        var extractDir = Path.Combine(stagingRoot, "stage");
        Directory.CreateDirectory(extractDir);
        ExtractTarGzSafely(tarGzPath, extractDir);

        var stagedExe = Path.Combine(extractDir, "helm");
        if (!File.Exists(stagedExe))
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, "The downloaded archive does not contain helm.");
        }

        if (!OperatingSystem.IsWindows())
        {
            var execMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(stagedExe, execMode);
            var stagedCollector = Path.Combine(extractDir, "helm-collector");
            if (File.Exists(stagedCollector))
            {
                File.SetUnixFileMode(stagedCollector, execMode);
            }
        }

        var installDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!IsDirectoryWritable(installDir))
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false,
                $"Cannot write to {installDir}. Extract the release archive manually or use the AppImage.");
        }

        var targetExe = Path.Combine(installDir, "helm");
        var scriptPath = Path.Combine(stagingRoot, "apply-update.sh");
        var relaunchArgs = BuildRelaunchArguments(CurrentAppArguments());

        File.WriteAllText(scriptPath, BuildUnixSwapScript(Environment.ProcessId, extractDir, installDir,
            targetExe, stagingRoot, relaunchArgs), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(scriptPath);
        using var helper = Process.Start(start);
        if (helper is null)
        {
            TryDeleteDirectory(stagingRoot);
            return new UpdateInstallResult(false, "Could not start the update helper.");
        }

        _shutdownAndLaunch(static () => { });
        return new UpdateInstallResult(true, "Installing update and restarting HELM (any installed collector will update next)…", Restarting: true);
    }

    private static string BuildWindowsSwapScript(int pid, string stageDir, string installDir, string targetExe,
        string stagingRoot, string[] args)
    {
        static string PsQuote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";
        var argArray = args.Length > 0
            ? "-ArgumentList @(" + string.Join(", ", args.Select(PsQuote)) + ")"
            : "";

        return $$"""
            $ErrorActionPreference = 'Stop'
            $deadline = (Get-Date).AddSeconds(20)
            while ((Get-Process -Id {{pid}} -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {
                Start-Sleep -Milliseconds 150
            }
            for ($i = 0; $i -lt 15; $i++) {
                try {
                    Copy-Item -Path (Join-Path {{PsQuote(stageDir)}} '*') -Destination {{PsQuote(installDir)}} -Recurse -Force
                    break
                } catch {
                    if ($i -eq 14) { throw }
                    Start-Sleep -Milliseconds 300
                }
            }
            Start-Process -FilePath {{PsQuote(targetExe)}} {{argArray}}
            Start-Sleep -Milliseconds 500
            Remove-Item -LiteralPath {{PsQuote(stagingRoot)}} -Recurse -Force -ErrorAction SilentlyContinue
            """;
    }

    private static string BuildUnixSwapScript(int pid, string stageDir, string installDir, string targetExe,
        string stagingRoot, string[] args)
    {
        static string ShQuote(string s) => "'" + s.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        var argSuffix = args.Length > 0 ? " " + string.Join(' ', args.Select(ShQuote)) : "";
        return $"""
            #!/bin/sh
            set -eu
            i=0
            while kill -0 {pid} 2>/dev/null && [ "$i" -lt 100 ]; do
                sleep 0.2
                i=$((i + 1))
            done
            cp -rf {ShQuote(stageDir)}/. {ShQuote(installDir)}/
            chmod 0755 {ShQuote(targetExe)}
            [ -f {ShQuote(Path.Combine(installDir, "helm-collector"))} ] && chmod 0755 {ShQuote(Path.Combine(installDir, "helm-collector"))}
            nohup {ShQuote(targetExe)}{argSuffix} >/dev/null 2>&1 &
            rm -rf {ShQuote(stagingRoot)}
            """;
    }

    private static bool IsRunningUnderDotnetHost() =>
        Environment.ProcessPath is { } path &&
        string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase);

    private static string[] CurrentAppArguments() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { Args: { } args }
            ? args
            : [.. Environment.GetCommandLineArgs().Skip(1)];

    /// <summary>Appends <c>--sync-collector</c> once so the relaunched build updates any installed background collector.</summary>
    internal static string[] BuildRelaunchArguments(IReadOnlyList<string> currentArgs)
    {
        var result = new List<string>(currentArgs.Count + 1);
        foreach (var arg in currentArgs)
        {
            if (!string.Equals(arg, "--sync-collector", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(arg);
            }
        }

        result.Add("--sync-collector");
        return [.. result];
    }

    private static bool IsDirectoryWritable(string directory)
    {
        var probe = Path.Combine(directory, ".helm-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void LaunchExecutable(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in arguments)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start);
    }

    private static bool ShutdownDesktop(Action afterExit)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
        {
            desktop.Exit -= OnExit;
            afterExit();
        }

        desktop.Exit += OnExit;
        if (desktop.TryShutdown())
        {
            return true;
        }

        desktop.Exit -= OnExit;
        return false;
    }

    private static string FormatMegabytes(long bytes) =>
        bytes <= 0 ? "size unknown" : $"{bytes / (1024.0 * 1024.0):0.0} MiB";

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}
