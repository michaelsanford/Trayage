using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Trayage.Core.Updates;

/// <summary>
/// Checks GitHub's public Releases API (unauthenticated) for a newer Trayage release and
/// resolves the download link matching the current Windows architecture (<c>win-x64</c> or
/// <c>win-arm64</c>).
/// </summary>
public sealed class GitHubReleaseUpdateChecker(
    IHttpClientFactory httpClientFactory,
    ILogger<GitHubReleaseUpdateChecker> logger,
    Uri? endpoint = null,
    string? platformRid = null) : IUpdateChecker
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/michaelsanford/Trayage/releases/latest";
    public const string FallbackReleasesUrl = "https://github.com/michaelsanford/Trayage/releases/latest";

    private const string GitHubHost = "github.com";
    private const string AllowedReleasePathPrefix = "/michaelsanford/Trayage/releases/";
    private const string AllowedDownloadPathPrefix = "/michaelsanford/Trayage/releases/download/";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Uri _endpoint = endpoint ?? new Uri(LatestReleaseApiUrl);
    private readonly string _platformRid = string.IsNullOrWhiteSpace(platformRid)
        ? AppVersion.CurrentPlatformRid()
        : platformRid;

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);

        try
        {
            var client = httpClientFactory.CreateClient(nameof(GitHubReleaseUpdateChecker));
            using var request = new HttpRequestMessage(HttpMethod.Get, _endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.TryAddWithoutValidation("User-Agent", BuildUserAgent(currentVersion));

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, currentVersion, PlatformRid: _platformRid);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    currentVersion,
                    PlatformRid: _platformRid,
                    ErrorMessage: "GitHub rate limit reached. Try again later.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    currentVersion,
                    PlatformRid: _platformRid,
                    ErrorMessage: $"GitHub returned HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            var payload = await JsonSerializer.DeserializeAsync<GitHubReleasePayload>(stream, cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);

            if (payload is null || payload.Draft || payload.Prerelease || string.IsNullOrWhiteSpace(payload.TagName))
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, currentVersion, PlatformRid: _platformRid);
            }

            if (!AppVersion.IsNewer(currentVersion, payload.TagName))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpToDate,
                    currentVersion,
                    LatestVersion: payload.TagName,
                    PlatformRid: _platformRid);
            }

            var releaseUrl = ValidateGitHubUrl(payload.HtmlUrl, AllowedReleasePathPrefix) ?? FallbackReleasesUrl;
            var (downloadUrl, downloadName) = FindPlatformDownload(payload.Assets);

            return new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                currentVersion,
                LatestVersion: payload.TagName,
                ReleaseUrl: releaseUrl,
                PlatformRid: _platformRid,
                DownloadUrl: downloadUrl,
                DownloadAssetName: downloadName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            logger.LogWarning(ex, "Update check timed out.");
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                currentVersion,
                PlatformRid: _platformRid,
                ErrorMessage: "Update check timed out.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Update check network error.");
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                currentVersion,
                PlatformRid: _platformRid,
                ErrorMessage: "Could not reach GitHub Releases.");
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Update check returned unreadable JSON.");
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                currentVersion,
                PlatformRid: _platformRid,
                ErrorMessage: "GitHub returned an unexpected response.");
        }
    }

    private (string? Url, string? AssetName) FindPlatformDownload(IReadOnlyList<GitHubReleaseAsset>? assets)
    {
        if (assets is null || assets.Count == 0)
        {
            return (null, null);
        }

        var suffix = $"-{_platformRid}.zip";
        foreach (var asset in assets)
        {
            if (string.IsNullOrWhiteSpace(asset.Name) ||
                !asset.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var validatedUrl = ValidateGitHubUrl(asset.BrowserDownloadUrl, AllowedDownloadPathPrefix);
            if (validatedUrl is not null)
            {
                return (validatedUrl, asset.Name);
            }
        }

        return (null, null);
    }

    private static string? ValidateGitHubUrl(string? raw, string requiredPathPrefix)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith(requiredPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private static string BuildUserAgent(string currentVersion)
    {
        var safe = AppVersion.TryParse(currentVersion, out var parsed)
            ? parsed.ToString()
            : "dev";
        return $"Trayage/{safe}";
    }

    private sealed class GitHubReleasePayload
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("draft")]
        public bool Draft { get; init; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; init; }

        [JsonPropertyName("assets")]
        public List<GitHubReleaseAsset>? Assets { get; init; }
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; init; }
    }
}
