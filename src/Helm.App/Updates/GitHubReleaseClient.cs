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

    public GitHubReleaseClient(string repository = ReleaseAssetSelector.DefaultRepository, HttpClient? httpClient = null,
        string? userAgentVersion = null, string apiBase = "https://api.github.com")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        Repository = repository;
        _apiBase = apiBase.TrimEnd('/');
        _http = httpClient ?? CreateDefaultHttpClient(userAgentVersion ?? "0.1.0");
    }

    public string Repository { get; }

    public async Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases,
        CancellationToken cancellationToken)
    {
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

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return ParseReleaseResponse(document.RootElement, includePrereleases);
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
