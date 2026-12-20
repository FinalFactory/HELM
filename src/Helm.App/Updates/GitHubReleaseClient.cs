using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Helm.App.Updates;

/// <summary>
/// Native-AOT-safe GitHub Releases client using <see cref="HttpClient"/> and <see cref="JsonDocument"/> (no reflection).
/// </summary>
public sealed class GitHubReleaseClient : IGitHubReleaseClient
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _webBase;

    public GitHubReleaseClient(string repository = ReleaseAssetSelector.DefaultRepository, HttpClient? httpClient = null,
        string? userAgentVersion = null, string apiBase = "https://api.github.com",
        string webBase = "https://github.com")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        Repository = repository;
        _apiBase = apiBase.TrimEnd('/');
        _webBase = webBase.TrimEnd('/');
        _http = httpClient ?? CreateDefaultHttpClient(userAgentVersion ?? "0.1.0");
    }

    public string Repository { get; }

    public async Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases,
        CancellationToken cancellationToken)
    {
        // Stable checks go through github.com's /releases/latest redirect + SHA256SUMS.txt first: no GitHub API
        // rate limit (unauthenticated api.github.com is capped at 60 requests/hour per IP).
        if (!includePrereleases)
        {
            var viaWeb = await TryGetLatestViaWebAsync(cancellationToken).ConfigureAwait(false);
            if (viaWeb is not null)
            {
                return viaWeb;
            }
        }

        var url = includePrereleases
            ? $"{_apiBase}/repos/{Repository}/releases?per_page=10"
            : $"{_apiBase}/repos/{Repository}/releases/latest";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // No published release yet (or repository is still private).
            return null;
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            // Fall back to the zero-rate-limit stable release endpoint when the API quota on this IP is exhausted.
            if (includePrereleases)
            {
                var fallback = await TryGetLatestViaWebAsync(cancellationToken).ConfigureAwait(false);
                if (fallback is not null)
                {
                    return fallback;
                }
            }

            throw new HttpRequestException(
                "GitHub API rate limit reached on this IP; try again in a few minutes.",
                null, response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return ParseReleaseResponse(document.RootElement, includePrereleases);
    }

    /// <summary>
    /// Resolves the latest stable release via <c>HEAD https://github.com/&lt;repo&gt;/releases/latest</c> (which
    /// redirects to <c>/releases/tag/&lt;tag&gt;</c>) and reads <c>SHA256SUMS.txt</c> to enumerate the release's
    /// assets. Avoids <c>api.github.com</c>'s 60 req/hr unauthenticated IP quota.
    /// </summary>
    private async Task<GitHubReleaseInfo?> TryGetLatestViaWebAsync(CancellationToken cancellationToken)
    {
        var latestUrl = $"{_webBase}/{Repository}/releases/latest";
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, latestUrl);
        using var headResponse = await _http.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (headResponse.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var targetUri = headResponse.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.RedirectKeepVerb or HttpStatusCode.PermanentRedirect
                ? headResponse.Headers.Location
                : headResponse.RequestMessage?.RequestUri;
        if (targetUri is not null && !targetUri.IsAbsoluteUri && Uri.TryCreate(new Uri(latestUrl), targetUri, out var resolved))
        {
            targetUri = resolved;
        }

        if (!TryExtractTagFromReleaseUrl(targetUri, out var tag) || !SemanticVersion.TryParse(tag, out var version))
        {
            return null;
        }

        var downloadBase = $"{_webBase}/{Repository}/releases/download/{Uri.EscapeDataString(tag)}";
        var checksumsUrl = $"{downloadBase}/{ReleaseAssetSelector.ChecksumsAssetName}";
        using var sumsResponse = await _http.GetAsync(checksumsUrl, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!sumsResponse.IsSuccessStatusCode)
        {
            return null;
        }

        var checksumsText = await sumsResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var entries = ReleaseAssetSelector.ParseChecksumEntries(checksumsText);
        if (entries.Count == 0)
        {
            return null;
        }

        var assets = new List<ReleaseAsset>(entries.Count + 1);
        foreach (var (fileName, _) in entries)
        {
            assets.Add(new ReleaseAsset(fileName, $"{downloadBase}/{Uri.EscapeDataString(fileName)}", 0));
        }

        assets.Add(new ReleaseAsset(ReleaseAssetSelector.ChecksumsAssetName, checksumsUrl, 0));
        var htmlUrl = $"{_webBase}/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}";
        return new GitHubReleaseInfo(tag, version, tag, htmlUrl, "", version.IsPrerelease, null, assets);
    }

    /// <summary>Extracts <c>vX.Y.Z</c> from a GitHub release tag URL (<c>…/releases/tag/vX.Y.Z</c>).</summary>
    public static bool TryExtractTagFromReleaseUrl(Uri? uri, out string tag)
    {
        tag = "";
        if (uri is null)
        {
            return false;
        }

        const string marker = "/releases/tag/";
        var path = uri.AbsolutePath;
        var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var raw = path[(index + marker.Length)..].Trim('/');
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('/'))
        {
            return false;
        }

        tag = Uri.UnescapeDataString(raw);
        return !string.IsNullOrWhiteSpace(tag);
    }

    public async Task<string?> DownloadTextAsync(string url, CancellationToken cancellationToken)
    {
        if (!ReleaseAssetSelector.IsTrustedDownloadUrl(url))
        {
            throw new InvalidOperationException($"Refusing to download from untrusted URL: {url}");
        }

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadFileAsync(string url, string destinationPath, IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!ReleaseAssetSelector.IsTrustedDownloadUrl(url))
        {
            throw new InvalidOperationException($"Refusing to download from untrusted URL: {url}");
        }

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 81_920, useAsync: true);

        var buffer = new byte[81_920];
        long received = 0;
        progress?.Report(new UpdateDownloadProgress(0, totalBytes));
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            progress?.Report(new UpdateDownloadProgress(received, totalBytes));
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Parses either a single release object (<c>/releases/latest</c>) or an array (<c>/releases</c>).</summary>
    public static GitHubReleaseInfo? ParseReleaseResponse(JsonElement root, bool includePrereleases)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            var single = ParseOneRelease(root);
            return single is not null && (includePrereleases || !single.IsPrerelease) ? single : null;
        }

        if (root.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        GitHubReleaseInfo? best = null;
        foreach (var item in root.EnumerateArray())
        {
            var candidate = ParseOneRelease(item);
            if (candidate is null || (!includePrereleases && candidate.IsPrerelease))
            {
                continue;
            }

            if (best is null || candidate.Version > best.Version)
            {
                best = candidate;
            }
        }

        return best;
    }

    private static GitHubReleaseInfo? ParseOneRelease(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (element.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        var tag = ReadString(element, "tag_name");
        if (!SemanticVersion.TryParse(tag, out var version))
        {
            return null;
        }

        var prerelease = (element.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
            || version.IsPrerelease;
        var name = ReadString(element, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = tag!;
        }

        var htmlUrl = ReadString(element, "html_url") ?? "";
        var body = ReadString(element, "body") ?? "";
        DateTimeOffset? published = element.TryGetProperty("published_at", out var pub) &&
            pub.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(pub.GetString(), out var dt)
                ? dt
                : null;

        var assets = new List<ReleaseAsset>();
        if (element.TryGetProperty("assets", out var assetArray) && assetArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var assetEl in assetArray.EnumerateArray())
            {
                var assetName = ReadString(assetEl, "name");
                var downloadUrl = ReadString(assetEl, "browser_download_url");
                var size = assetEl.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var bytes) ? bytes : 0;
                if (!string.IsNullOrWhiteSpace(assetName) && !string.IsNullOrWhiteSpace(downloadUrl))
                {
                    assets.Add(new ReleaseAsset(assetName, downloadUrl, size));
                }
            }
        }

        return new GitHubReleaseInfo(tag!, version, name, htmlUrl, body, prerelease, published, assets);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static HttpClient CreateDefaultHttpClient(string version)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"HELM/{version}");
        return client;
    }
}
