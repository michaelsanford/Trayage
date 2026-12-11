namespace Trayage.Core.Updates;

/// <summary>Details of an available Trayage release, including the platform-matched zip URL when present.</summary>
public sealed record UpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string PlatformRid,
    string? DownloadUrl,
    string? DownloadAssetName);

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

/// <summary>Outcome of a single update check against GitHub Releases.</summary>
public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? ReleaseUrl = null,
    string? PlatformRid = null,
    string? DownloadUrl = null,
    string? DownloadAssetName = null,
    string? ErrorMessage = null)
{
    public UpdateInfo? ToUpdateInfo() =>
        Status == UpdateCheckStatus.UpdateAvailable && LatestVersion is not null && ReleaseUrl is not null
            ? new UpdateInfo(
                CurrentVersion,
                LatestVersion,
                ReleaseUrl,
                PlatformRid ?? AppVersion.CurrentPlatformRid(),
                DownloadUrl,
                DownloadAssetName)
            : null;
}
