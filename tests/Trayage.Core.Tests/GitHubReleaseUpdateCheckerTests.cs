using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Trayage.Core.Updates;

namespace Trayage.Core.Tests;

public sealed class GitHubReleaseUpdateCheckerTests
{
    private static string ReleaseJson(
        string tag = "v1.2.0",
        string htmlUrl = "https://github.com/michaelsanford/Trayage/releases/tag/v1.2.0",
        bool draft = false,
        bool prerelease = false,
        string? x64Url = "https://github.com/michaelsanford/Trayage/releases/download/v1.2.0/trayage-v1.2.0-win-x64.zip",
        string? arm64Url = "https://github.com/michaelsanford/Trayage/releases/download/v1.2.0/trayage-v1.2.0-win-arm64.zip")
    {
        var assets = new List<string>();
        if (x64Url is not null)
        {
            assets.Add($$"""{"name":"trayage-{{tag}}-win-x64.zip","browser_download_url":"{{x64Url}}"}""");
        }

        if (arm64Url is not null)
        {
            assets.Add($$"""{"name":"trayage-{{tag}}-win-arm64.zip","browser_download_url":"{{arm64Url}}"}""");
        }

        return $$"""
            {
              "tag_name": "{{tag}}",
              "html_url": "{{htmlUrl}}",
              "draft": {{(draft ? "true" : "false")}},
              "prerelease": {{(prerelease ? "true" : "false")}},
              "assets": [{{string.Join(",", assets)}}]
            }
            """;
    }

    [Theory]
    [InlineData("win-x64", "trayage-v1.2.0-win-x64.zip")]
    [InlineData("win-arm64", "trayage-v1.2.0-win-arm64.zip")]
    public async Task CheckAsync_NewerRelease_PicksMatchingPlatformAsset(string rid, string expectedAsset)
    {
        HttpRequestMessage? captured = null;
        var factory = TestHttp.Factory(req =>
        {
            captured = req;
            return TestHttp.Json(HttpStatusCode.OK, ReleaseJson());
        });

        var checker = new GitHubReleaseUpdateChecker(
            factory, NullLogger<GitHubReleaseUpdateChecker>.Instance, platformRid: rid);

        var result = await checker.CheckAsync("1.0.0", CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("v1.2.0", result.LatestVersion);
        Assert.Equal("https://github.com/michaelsanford/Trayage/releases/tag/v1.2.0", result.ReleaseUrl);
        Assert.Equal(rid, result.PlatformRid);
        Assert.Equal($"https://github.com/michaelsanford/Trayage/releases/download/v1.2.0/{expectedAsset}", result.DownloadUrl);
        Assert.Equal(expectedAsset, result.DownloadAssetName);

        Assert.NotNull(captured);
        Assert.Null(captured.Headers.Authorization);
        Assert.Contains(captured.Headers.Accept, h => h.MediaType == "application/vnd.github+json");
        Assert.True(captured.Headers.UserAgent.Count > 0);
    }

    [Fact]
    public async Task CheckAsync_NewerReleaseWithoutMatchingZip_StillReturnsReleaseUrl()
    {
        var factory = TestHttp.Factory(_ => TestHttp.Json(HttpStatusCode.OK, ReleaseJson(arm64Url: null)));
        var checker = new GitHubReleaseUpdateChecker(
            factory, NullLogger<GitHubReleaseUpdateChecker>.Instance, platformRid: "win-arm64");

        var result = await checker.CheckAsync("1.0.0", CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("https://github.com/michaelsanford/Trayage/releases/tag/v1.2.0", result.ReleaseUrl);
        Assert.Null(result.DownloadUrl);
        Assert.Null(result.DownloadAssetName);
    }

    [Fact]
    public async Task CheckAsync_UntrustedUrls_FallBackAndRejectDownloadUrl()
    {
        var json = ReleaseJson(
            htmlUrl: "https://evil.example/phish",
            x64Url: "http://github.com/michaelsanford/Trayage/releases/download/v1.2.0/trayage-v1.2.0-win-x64.zip");
        var factory = TestHttp.Factory(_ => TestHttp.Json(HttpStatusCode.OK, json));
        var checker = new GitHubReleaseUpdateChecker(
            factory, NullLogger<GitHubReleaseUpdateChecker>.Instance, platformRid: "win-x64");

        var result = await checker.CheckAsync("1.0.0", CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(GitHubReleaseUpdateChecker.FallbackReleasesUrl, result.ReleaseUrl);
        Assert.Null(result.DownloadUrl);
        Assert.Null(result.DownloadAssetName);
    }

    [Theory]
    [InlineData("1.2.0", "v1.2.0")]
    [InlineData("1.3.0", "v1.2.0")]
    public async Task CheckAsync_SameOrOlderRelease_ReturnsUpToDate(string current, string tag)
    {
        var factory = TestHttp.Factory(_ => TestHttp.Json(HttpStatusCode.OK, ReleaseJson(tag: tag)));
        var checker = new GitHubReleaseUpdateChecker(factory, NullLogger<GitHubReleaseUpdateChecker>.Instance);

        var result = await checker.CheckAsync(current, CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CheckAsync_DraftOrPrerelease_ReturnsUpToDate(bool draft, bool prerelease)
    {
        var factory = TestHttp.Factory(_ => TestHttp.Json(HttpStatusCode.OK, ReleaseJson(draft: draft, prerelease: prerelease)));
        var checker = new GitHubReleaseUpdateChecker(factory, NullLogger<GitHubReleaseUpdateChecker>.Instance);

        var result = await checker.CheckAsync("1.0.0", CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Fact]
    public async Task CheckAsync_NotFound_ReturnsUpToDate()
    {
        var factory = TestHttp.Factory(_ => TestHttp.Json(HttpStatusCode.NotFound, "{}"));
        var checker = new GitHubReleaseUpdateChecker(factory, NullLogger<GitHubReleaseUpdateChecker>.Instance);

        var result = await checker.CheckAsync("1.0.0", CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task CheckAsync_HttpError_ReturnsFailed(HttpStatusCode status)
    {
        var factory = TestHttp.Factory(_ => TestHttp.Json(status, "{}"));
        var checker = new GitHubReleaseUpdateChecker(factory, NullLogger<GitHubReleaseUpdateChecker>.Instance);

        var result = await checker.CheckAsync("1.0.0", CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task CheckAsync_NetworkExceptionOrMalformedJson_ReturnsFailed()
    {
        var networkFactory = TestHttp.Factory((Func<HttpRequestMessage, HttpResponseMessage>)(_ => throw new HttpRequestException("offline")));
        var networkChecker = new GitHubReleaseUpdateChecker(networkFactory, NullLogger<GitHubReleaseUpdateChecker>.Instance);

        var networkResult = await networkChecker.CheckAsync("1.0.0", CancellationToken.None);
        Assert.Equal(UpdateCheckStatus.Failed, networkResult.Status);

        var jsonFactory = TestHttp.Factory(_ => TestHttp.Json(HttpStatusCode.OK, "{not-json"));
        var jsonChecker = new GitHubReleaseUpdateChecker(jsonFactory, NullLogger<GitHubReleaseUpdateChecker>.Instance);

        var jsonResult = await jsonChecker.CheckAsync("1.0.0", CancellationToken.None);
        Assert.Equal(UpdateCheckStatus.Failed, jsonResult.Status);
    }
}
