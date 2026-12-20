using System.Runtime.InteropServices;

namespace Helm.App.Updates;

/// <summary>Packaging format of the running HELM installation, deciding which GitHub Release asset to download.</summary>
public enum UpdatePackageKind
{
    Unsupported,
    WindowsZip,
    LinuxAppImage,
    LinuxTarball,
    MacOsTarball,
}

/// <summary>One downloadable file attached to a GitHub Release.</summary>
public sealed record ReleaseAsset(string Name, string DownloadUrl, long SizeBytes);

/// <summary>Release metadata returned by the GitHub Releases API.</summary>
public sealed record GitHubReleaseInfo(
    string TagName,
    SemanticVersion Version,
    string Name,
    string HtmlUrl,
    string Body,
    bool IsPrerelease,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<ReleaseAsset> Assets);

/// <summary>Outcome of checking GitHub Releases against the running version.</summary>
public sealed record UpdateCheckResult(
    bool Succeeded,
    bool UpdateAvailable,
    string CurrentVersion,
    GitHubReleaseInfo? Release,
    ReleaseAsset? Asset,
    UpdatePackageKind PackageKind,
    string Message);

/// <summary>Progress reported while downloading a release asset.</summary>
public readonly record struct UpdateDownloadProgress(long BytesReceived, long? TotalBytes)
{
    public double? Fraction => TotalBytes is > 0 ? Math.Clamp((double)BytesReceived / TotalBytes.Value, 0, 1) : null;
}

/// <summary>Outcome of downloading, verifying, and staging an update.</summary>
public sealed record UpdateInstallResult(bool Succeeded, string Message, bool Restarting = false, bool Cancelled = false);

/// <summary>Queries GitHub Releases and downloads assets (injectable for tests).</summary>
public interface IGitHubReleaseClient
{
    string Repository { get; }

    Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken);

    Task<string?> DownloadTextAsync(string url, CancellationToken cancellationToken);

    Task DownloadFileAsync(string url, string destinationPath, IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>Checks, downloads, verifies, and applies GitHub Release updates.</summary>
public interface IAppUpdater
{
    string RepositoryUrl { get; }

    UpdatePackageKind PackageKind { get; }

    Task<UpdateCheckResult> CheckAsync(string currentVersion, bool includePrereleases, CancellationToken cancellationToken);

    Task<UpdateInstallResult> DownloadAndInstallAsync(GitHubReleaseInfo release, ReleaseAsset asset,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken cancellationToken);
}

/// <summary>Pure helpers for selecting platform assets, checking URLs, and parsing <c>SHA256SUMS.txt</c>.</summary>
public static class ReleaseAssetSelector
{
    public const string DefaultRepository = "FinalFactory/HELM";
    public const string ChecksumsAssetName = "SHA256SUMS.txt";

    private static readonly string[] TrustedHosts =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "codeload.github.com",
    ];

    /// <summary>Detects which release package format matches this running instance.</summary>
    public static UpdatePackageKind DetectCurrentPackageKind() => DetectPackageKind(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsLinux(),
        OperatingSystem.IsMacOS(),
        RuntimeInformation.ProcessArchitecture,
        Environment.GetEnvironmentVariable("APPIMAGE"));

    public static UpdatePackageKind DetectPackageKind(bool isWindows, bool isLinux, bool isMacOs,
        Architecture architecture, string? appImageEnv)
    {
        if (isWindows && architecture == Architecture.X64)
        {
            return UpdatePackageKind.WindowsZip;
        }

        if (isLinux && architecture == Architecture.X64)
        {
            return !string.IsNullOrWhiteSpace(appImageEnv)
                ? UpdatePackageKind.LinuxAppImage
                : UpdatePackageKind.LinuxTarball;
        }

        if (isMacOs && architecture == Architecture.Arm64)
        {
            return UpdatePackageKind.MacOsTarball;
        }

        return UpdatePackageKind.Unsupported;
    }

    /// <summary>Expected asset filename in GitHub Releases (produced by <c>.github/workflows/release.yml</c>).</summary>
    public static string? ExpectedAssetName(UpdatePackageKind kind) => kind switch
    {
        UpdatePackageKind.WindowsZip => "helm-win-x64.zip",
        UpdatePackageKind.LinuxAppImage => "HELM-x86_64.AppImage",
        UpdatePackageKind.LinuxTarball => "helm-linux-x64.tar.gz",
        UpdatePackageKind.MacOsTarball => "helm-osx-arm64.tar.gz",
        _ => null,
    };

    /// <summary>Picks the release asset matching <paramref name="kind"/>, or null when the release lacks one.</summary>
    public static ReleaseAsset? SelectAsset(IReadOnlyList<ReleaseAsset> assets, UpdatePackageKind kind)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var expected = ExpectedAssetName(kind);
        if (expected is null)
        {
            return null;
        }

        foreach (var asset in assets)
        {
            if (string.Equals(asset.Name, expected, StringComparison.OrdinalIgnoreCase))
            {
                return asset;
            }
        }

        // Fallback for Linux AppImage if a release only shipped a differently cased .AppImage for x86_64.
        if (kind == UpdatePackageKind.LinuxAppImage)
        {
            foreach (var asset in assets)
            {
                if (asset.Name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) &&
                    asset.Name.Contains("x86_64", StringComparison.OrdinalIgnoreCase))
                {
                    return asset;
                }
            }
        }

        return null;
    }

    /// <summary>Finds the <c>SHA256SUMS.txt</c> asset attached to a release, if present.</summary>
    public static ReleaseAsset? FindChecksumsAsset(IReadOnlyList<ReleaseAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        foreach (var asset in assets)
        {
            if (string.Equals(asset.Name, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
            {
                return asset;
            }
        }

        return null;
    }

    /// <summary>
    /// Parses GNU <c>sha256sum</c> output (<c>&lt;64-hex&gt;  &lt;filename&gt;</c>) and returns the expected hex hash
    /// for <paramref name="fileName"/>, or null when not listed.
    /// </summary>
    public static string? ParseChecksumFor(string? checksumsText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        foreach (var (name, hash) in ParseChecksumEntries(checksumsText))
        {
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
        }

        return null;
    }

    /// <summary>Parses all valid <c>&lt;64-hex&gt;  &lt;filename&gt;</c> entries from a <c>SHA256SUMS.txt</c> file.</summary>
    public static IReadOnlyList<(string FileName, string Sha256)> ParseChecksumEntries(string? checksumsText)
    {
        if (string.IsNullOrWhiteSpace(checksumsText))
        {
            return [];
        }

        var entries = new List<(string FileName, string Sha256)>();
        foreach (var rawLine in checksumsText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 66)
            {
                continue;
            }

            var space = line.IndexOfAny([' ', '\t']);
            if (space != 64)
            {
                continue;
            }

            var hash = line[..64];
            if (!IsHex64(hash))
            {
                continue;
            }

            var name = line[64..].TrimStart(' ', '\t', '*');
            if (!string.IsNullOrWhiteSpace(name) && !name.Contains('/') && !name.Contains('\\'))
            {
                entries.Add((name, hash.ToLowerInvariant()));
            }
        }

        return entries;
    }

    /// <summary>Ensures a download URL uses HTTPS and points to a trusted GitHub host.</summary>
    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var host in TrustedHosts)
        {
            if (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHex64(string text)
    {
        if (text.Length != 64)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
