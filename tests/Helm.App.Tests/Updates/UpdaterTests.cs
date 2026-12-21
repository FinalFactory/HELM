using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Helm.App.Tests.Shell;
using Helm.App.Updates;
using Helm.App.ViewModels.Settings;
using Helm.Ipc.CollectorService;

namespace Helm.App.Tests.Updates;

public sealed class UpdaterTests
{
    [Theory]
    [InlineData("0.1.0", 0, 1, 0, null)]
    [InlineData("v0.2.3", 0, 2, 3, null)]
    [InlineData("V1.2.3-beta.1+sha.abcdef", 1, 2, 3, "beta.1")]
    [InlineData("1.0.0.0", 1, 0, 0, null)]
    [InlineData("2.5", 2, 5, 0, null)]
    public void Semantic_versions_parse_tags_and_informational_versions(string text, int major, int minor, int patch,
        string? prerelease)
    {
        Assert.True(SemanticVersion.TryParse(text, out var version));
        Assert.Equal(new SemanticVersion(major, minor, patch, prerelease), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("v1")]
    [InlineData("1.2.3-")]
    public void Invalid_versions_are_rejected(string text)
    {
        Assert.False(SemanticVersion.TryParse(text, out _));
    }

    private static readonly string[] OrderedVersions =
    [
        "0.1.0",
        "0.2.0-alpha.1",
        "0.2.0-beta.2",
        "0.2.0-beta.10",
        "0.2.0-rc.1",
        "0.2.0",
        "1.0.0",
    ];

    [Fact]
    public void Semantic_version_ordering_follows_semver_precedence()
    {
        var ordered = OrderedVersions
            .Select(static s => { Assert.True(SemanticVersion.TryParse(s, out var v)); return v; })
            .ToArray();

        for (var i = 0; i < ordered.Length - 1; i++)
        {
            Assert.True(ordered[i] < ordered[i + 1], $"{ordered[i]} should be < {ordered[i + 1]}");
            Assert.True(ordered[i + 1] > ordered[i], $"{ordered[i + 1]} should be > {ordered[i]}");
        }
    }

    [Fact]
    public void Platform_package_kind_detects_linux_appimage_vs_tarball_windows_and_macos()
    {
        Assert.Equal(UpdatePackageKind.WindowsZip,
            ReleaseAssetSelector.DetectPackageKind(true, false, false, Architecture.X64, null));
        Assert.Equal(UpdatePackageKind.LinuxAppImage,
            ReleaseAssetSelector.DetectPackageKind(false, true, false, Architecture.X64, "/home/alice/HELM-x86_64.AppImage"));
        Assert.Equal(UpdatePackageKind.LinuxTarball,
            ReleaseAssetSelector.DetectPackageKind(false, true, false, Architecture.X64, null));
        Assert.Equal(UpdatePackageKind.MacOsTarball,
            ReleaseAssetSelector.DetectPackageKind(false, false, true, Architecture.Arm64, null));
        Assert.Equal(UpdatePackageKind.Unsupported,
            ReleaseAssetSelector.DetectPackageKind(false, true, false, Architecture.Arm64, null));
    }

    [Fact]
    public void Checksums_parser_and_url_validator_enforce_security_rules()
    {
        var sums = """
            98f20b51be4676ee81eb754f494761aa8c8e6398190b5b75e016f2715eb10ff5  HELM-x86_64.AppImage
            aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa *helm-win-x64.zip
            short  ignored.bin
            """;

        Assert.Equal("98f20b51be4676ee81eb754f494761aa8c8e6398190b5b75e016f2715eb10ff5",
            ReleaseAssetSelector.ParseChecksumFor(sums, "HELM-x86_64.AppImage"));
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ReleaseAssetSelector.ParseChecksumFor(sums, "helm-win-x64.zip"));
        Assert.Null(ReleaseAssetSelector.ParseChecksumFor(sums, "ignored.bin"));
        Assert.Null(ReleaseAssetSelector.ParseChecksumFor(sums, "missing.zip"));

        Assert.True(ReleaseAssetSelector.IsTrustedDownloadUrl("https://github.com/FinalFactory/HELM/releases/download/v0.2.0/HELM-x86_64.AppImage"));
        Assert.True(ReleaseAssetSelector.IsTrustedDownloadUrl("https://objects.githubusercontent.com/some/path"));
        Assert.False(ReleaseAssetSelector.IsTrustedDownloadUrl("http://github.com/FinalFactory/HELM/releases"));
        Assert.False(ReleaseAssetSelector.IsTrustedDownloadUrl("https://evil.example/HELM-x86_64.AppImage"));
    }

    [Fact]
    public void GitHub_release_json_parser_handles_latest_and_prerelease_lists()
    {
        const string json = """
        [
          {
            "tag_name": "v0.3.0-beta.1",
            "name": "HELM 0.3.0 Beta 1",
            "draft": false,
            "prerelease": true,
            "html_url": "https://github.com/FinalFactory/HELM/releases/tag/v0.3.0-beta.1",
            "body": "Beta changes",
            "published_at": "2026-12-20T09:00:00Z",
            "assets": [
              { "name": "HELM-x86_64.AppImage", "browser_download_url": "https://github.com/FinalFactory/HELM/releases/download/v0.3.0-beta.1/HELM-x86_64.AppImage", "size": 19675640 },
              { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/FinalFactory/HELM/releases/download/v0.3.0-beta.1/SHA256SUMS.txt", "size": 300 }
            ]
          },
          {
            "tag_name": "v0.2.0",
            "name": "HELM 0.2.0",
            "draft": false,
            "prerelease": false,
            "html_url": "https://github.com/FinalFactory/HELM/releases/tag/v0.2.0",
            "body": "Stable release",
            "assets": [
              { "name": "helm-win-x64.zip", "browser_download_url": "https://github.com/FinalFactory/HELM/releases/download/v0.2.0/helm-win-x64.zip", "size": 15000000 },
              { "name": "HELM-x86_64.AppImage", "browser_download_url": "https://github.com/FinalFactory/HELM/releases/download/v0.2.0/HELM-x86_64.AppImage", "size": 19000000 }
            ]
          },
          {
            "tag_name": "v0.4.0",
            "draft": true,
            "prerelease": false,
            "assets": []
          }
        ]
        """;

        using var doc = JsonDocument.Parse(json);
        var stable = GitHubReleaseClient.ParseReleaseResponse(doc.RootElement, includePrereleases: false);
        Assert.NotNull(stable);
        Assert.Equal("v0.2.0", stable!.TagName);
        Assert.Equal("HELM-x86_64.AppImage", ReleaseAssetSelector.SelectAsset(stable.Assets, UpdatePackageKind.LinuxAppImage)?.Name);
        Assert.Equal("helm-win-x64.zip", ReleaseAssetSelector.SelectAsset(stable.Assets, UpdatePackageKind.WindowsZip)?.Name);

        var beta = GitHubReleaseClient.ParseReleaseResponse(doc.RootElement, includePrereleases: true);
        Assert.NotNull(beta);
        Assert.Equal("v0.3.0-beta.1", beta!.TagName);
        Assert.Equal("SHA256SUMS.txt", ReleaseAssetSelector.FindChecksumsAsset(beta.Assets)?.Name);
    }

    [Fact]
    public async Task Updater_check_detects_up_to_date_and_available_appimage_release()
    {
        var release = new GitHubReleaseInfo(
            "v0.2.0", new SemanticVersion(0, 2, 0), "HELM 0.2.0",
            "https://github.com/FinalFactory/HELM/releases/tag/v0.2.0", "", false, null,
            [new ReleaseAsset("HELM-x86_64.AppImage", "https://github.com/FinalFactory/HELM/releases/download/v0.2.0/HELM-x86_64.AppImage", 20_000_000)]);

        var client = new FakeReleaseClient(release);
        var updater = new AppUpdater(client, UpdatePackageKind.LinuxAppImage);

        var available = await updater.CheckAsync("0.1.0", includePrereleases: false, TestContext.Current.CancellationToken);
        Assert.True(available.Succeeded);
        Assert.True(available.UpdateAvailable);
        Assert.Equal("HELM-x86_64.AppImage", available.Asset?.Name);

        var upToDate = await updater.CheckAsync("0.2.0", includePrereleases: false, TestContext.Current.CancellationToken);
        Assert.True(upToDate.Succeeded);
        Assert.False(upToDate.UpdateAvailable);
    }

    [Fact]
    public void Zip_and_tar_extractors_reject_path_traversal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "helm-extract-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var evilZip = Path.Combine(dir, "evil.zip");
            using (var zip = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../escape.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("bad");
            }

            Assert.Throws<InvalidDataException>(() => AppUpdater.ExtractZipSafely(evilZip, Path.Combine(dir, "out-zip")));

            var evilTar = Path.Combine(dir, "evil.tar.gz");
            using (var fs = File.Create(evilTar))
            using (var gz = new GZipStream(fs, CompressionMode.Compress))
            using (var tw = new TarWriter(gz))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "../escape.txt")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("bad")),
                };
                tw.WriteEntry(entry);
            }

            Assert.Throws<InvalidDataException>(() => AppUpdater.ExtractTarGzSafely(evilTar, Path.Combine(dir, "out-tar")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Updates_view_model_checks_persists_toggles_and_installs()
    {
        using var session = new RecordingSession();
        var release = new GitHubReleaseInfo(
            "v0.2.0", new SemanticVersion(0, 2, 0), "HELM 0.2.0",
            "https://github.com/FinalFactory/HELM/releases/tag/v0.2.0", "", false, null,
            [new ReleaseAsset("helm-win-x64.zip", "https://github.com/FinalFactory/HELM/releases/download/v0.2.0/helm-win-x64.zip", 15_000_000)]);
        var fakeUpdater = new FakeAppUpdater(release);
        string? announcedTag = null;
        using var vm = new UpdatesViewModel(session, fakeUpdater, "0.1.0", TestData.Inline, _ => { });
        vm.UpdateAvailableChanged += tag => announcedTag = tag;

        // Default: opt-in toggles are off.
        Assert.False(vm.CheckOnStartup);
        Assert.False(vm.IncludePrereleases);

        vm.CheckOnStartup = true;
        Assert.True(session.Settings.Updates.CheckOnStartup);

        await vm.CheckAsync();
        Assert.Equal("UPDATE AVAILABLE", vm.StatusBadge);
        Assert.True(vm.ShowInstall);
        Assert.Equal("Download & install v0.2.0", vm.InstallButtonText);
        Assert.Equal("v0.2.0", announcedTag);

        await vm.InstallAsync();
        Assert.Equal("RESTARTING…", vm.StatusBadge);
        Assert.False(vm.ShowInstall);
        Assert.Null(announcedTag);
    }

    [Fact]
    public async Task Stable_release_check_uses_web_redirect_and_checksums_without_hitting_api_rate_limit()
    {
        var requestedUrls = new List<string>();
        using var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add($"{req.Method} {url}");
            if (req.Method == HttpMethod.Head && url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/FinalFactory/HELM/releases/tag/v0.1.1");
                return redirect;
            }

            if (url.EndsWith("/releases/download/v0.1.1/SHA256SUMS.txt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "2e421866fb8b341e7ffa3b827e144a4613846c9d99916a5c89e1f35891237631  helm-win-x64.zip\n" +
                        "3b43067a0d1d1914086e871d80d7573c0611d73fec8e79f9e5b5a4d4570aeacb  HELM-x86_64.AppImage\n"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient: http);

        var release = await client.GetLatestReleaseAsync(includePrereleases: false, CancellationToken.None);

        Assert.NotNull(release);
        Assert.Equal("v0.1.1", release.TagName);
        Assert.Equal(new SemanticVersion(0, 1, 1), release.Version);
        Assert.Equal("https://github.com/FinalFactory/HELM/releases/tag/v0.1.1", release.HtmlUrl);
        Assert.NotNull(ReleaseAssetSelector.SelectAsset(release.Assets, UpdatePackageKind.WindowsZip));
        Assert.NotNull(ReleaseAssetSelector.SelectAsset(release.Assets, UpdatePackageKind.LinuxAppImage));
        Assert.NotNull(ReleaseAssetSelector.FindChecksumsAsset(release.Assets));
        Assert.DoesNotContain(requestedUrls, u => u.Contains("api.github.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prerelease_check_falls_back_to_web_redirect_when_api_is_rate_limited()
    {
        using var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { ReasonPhrase = "rate limit exceeded" };
            }

            if (req.Method == HttpMethod.Head && url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/FinalFactory/HELM/releases/tag/v0.1.1");
                return redirect;
            }

            if (url.EndsWith("/releases/download/v0.1.1/SHA256SUMS.txt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "2e421866fb8b341e7ffa3b827e144a4613846c9d99916a5c89e1f35891237631  helm-win-x64.zip\n"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(httpClient: http);

        var release = await client.GetLatestReleaseAsync(includePrereleases: true, CancellationToken.None);

        Assert.NotNull(release);
        Assert.Equal("v0.1.1", release.TagName);
    }

    [Fact]
    public void Relaunch_arguments_include_sync_collector_once_and_startup_options_parses_it()
    {
        var args = AppUpdater.BuildRelaunchArguments(["--page", "settings", "--sync-collector"]);
        Assert.Equal(["--page", "settings", "--sync-collector"], args);

        var parsed = StartupOptions.Parse(args, null);
        Assert.True(parsed.SyncCollector);
        Assert.Equal("settings", parsed.StartPage);
        Assert.Empty(parsed.Unknown);
    }

    [Fact]
    public void Updates_panel_surfaces_outdated_collector_and_updates_it_directly()
    {
        using var session = new RecordingSession();
        var release = new GitHubReleaseInfo("v0.2.0", new SemanticVersion(0, 2, 0), "v0.2.0",
            "https://github.com/FinalFactory/HELM/releases/tag/v0.2.0", "", false, null,
            [new ReleaseAsset("helm-win-x64.zip", "https://github.com/FinalFactory/HELM/releases/download/v0.2.0/helm-win-x64.zip", 1024)]);
        var serviceManager = new FakeOutdatedServiceManager();
        using var vm = new UpdatesViewModel(session, new FakeAppUpdater(release), "0.1.1",
            post: TestData.Inline, openUrl: _ => { }, serviceManager: serviceManager, background: TestData.Inline);

        CollectorInstallScope? lastScope = CollectorInstallScope.System;
        var collectorUpdatedCount = 0;
        vm.OutdatedCollectorChanged += s => lastScope = s;
        vm.CollectorUpdated += () => collectorUpdatedCount++;

        Assert.True(vm.HasOutdatedCollector);
        Assert.Equal("Update system service", vm.UpdateCollectorButtonText);

        vm.UpdateCollectorCommand.Execute(null);

        Assert.Equal(1, serviceManager.UpdateCalls);
        Assert.False(vm.HasOutdatedCollector);
        Assert.Null(lastScope);
        Assert.Equal(1, collectorUpdatedCount);
        Assert.False(vm.CollectorUpdateFailed);
    }

    private sealed class FakeOutdatedServiceManager : ICollectorServiceManager
    {
        public bool Outdated { get; set; } = true;
        public int UpdateCalls { get; private set; }
        public string? BundledExecutable => @"C:\apps\helm\helm-collector.exe";

        public CollectorInstallStatus GetStatus(CollectorInstallScope scope) => scope == CollectorInstallScope.System
            ? new(scope, IsInstalled: true, IsRunning: true, IsOutdated: Outdated, AcceptsChanges: true,
                InstalledPath: @"C:\Program Files\HELM\helm-collector.exe", Detail: Outdated ? "Update available" : "Running")
            : new(scope, IsInstalled: false, IsRunning: false, IsOutdated: false, AcceptsChanges: true,
                InstalledPath: null, Detail: "Not installed.");

        public CollectorActionResult Run(CollectorInstallScope scope, CollectorServiceAction action, bool acceptChanges = true)
        {
            if (scope == CollectorInstallScope.System && action == CollectorServiceAction.Update)
            {
                UpdateCalls++;
                Outdated = false;
                return new(true, "System service updated and restarted.");
            }

            return new(false, "Unexpected call.");
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class FakeReleaseClient(GitHubReleaseInfo? release) : IGitHubReleaseClient
    {
        public string Repository => ReleaseAssetSelector.DefaultRepository;

        public Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken) =>
            Task.FromResult(release);

        public Task<string?> DownloadTextAsync(string url, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);

        public Task DownloadFileAsync(string url, string destinationPath, IProgress<UpdateDownloadProgress>? progress,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeAppUpdater(GitHubReleaseInfo release) : IAppUpdater
    {
        public string RepositoryUrl => "https://github.com/FinalFactory/HELM/releases";
        public UpdatePackageKind PackageKind => UpdatePackageKind.WindowsZip;

        public Task<UpdateCheckResult> CheckAsync(string currentVersion, bool includePrereleases, CancellationToken cancellationToken) =>
            Task.FromResult(new UpdateCheckResult(true, true, currentVersion, release, release.Assets[0],
                PackageKind, $"HELM {release.TagName} is available."));

        public Task<UpdateInstallResult> DownloadAndInstallAsync(GitHubReleaseInfo r, ReleaseAsset asset,
            IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken)
        {
            progress?.Report(new UpdateDownloadProgress(asset.SizeBytes, asset.SizeBytes));
            return Task.FromResult(new UpdateInstallResult(true, "Installing update and restarting HELM…", Restarting: true));
        }
    }
}
