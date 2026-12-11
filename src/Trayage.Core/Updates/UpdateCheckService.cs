using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Trayage.Core.Configuration;
using Trayage.Core.Notifications;

namespace Trayage.Core.Updates;

/// <summary>Provides the running application's version string for update comparison.</summary>
public interface IAppVersionProvider
{
    string CurrentVersion { get; }
}

/// <summary>
/// Checks GitHub Releases once a week for a newer Trayage version when automatic checks are
/// enabled, surfaces a one-time toast per release version, and supports on-demand manual checks.
/// </summary>
public sealed class UpdateCheckService(
    IUpdateChecker checker,
    UpdateState state,
    ISettingsStore settings,
    IToastNotifier notifier,
    IAppVersionProvider versionProvider,
    ILogger<UpdateCheckService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromDays(7);
    private static readonly TimeSpan DisabledPollDelay = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterFailureDelay = TimeSpan.FromHours(1);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, _timeProvider, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = NextDelay();
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, _timeProvider, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                // Re-evaluate settings/last-check time after waking up (a manual check or toggle
                // change may have happened in the meantime).
                continue;
            }

            try
            {
                var result = await CheckOnceAsync(manual: false, stoppingToken).ConfigureAwait(false);
                var afterCheckDelay = result?.Status == UpdateCheckStatus.Failed
                    ? RetryAfterFailureDelay
                    : CheckInterval;

                await Task.Delay(afterCheckDelay, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unexpected error during scheduled update check.");
                try
                {
                    await Task.Delay(RetryAfterFailureDelay, _timeProvider, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Runs an immediate update check regardless of the automatic-check setting.</summary>
    public async Task<UpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken) =>
        (await CheckOnceAsync(manual: true, cancellationToken).ConfigureAwait(false))!;

    internal async Task<UpdateCheckResult?> CheckOnceAsync(bool manual, CancellationToken cancellationToken)
    {
        if (!manual && !settings.Load().CheckForUpdates)
        {
            return null;
        }

        var result = await checker.CheckAsync(versionProvider.CurrentVersion, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        state.SetResult(result, now);

        if (result.Status == UpdateCheckStatus.Failed)
        {
            return result;
        }

        // Reload before saving so concurrent account/UI edits aren't overwritten.
        var currentSettings = settings.Load();
        currentSettings.LastUpdateCheckUtc = now;

        if (!manual &&
            result.Status == UpdateCheckStatus.UpdateAvailable &&
            result.LatestVersion is not null &&
            !string.Equals(currentSettings.LastNotifiedUpdateVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            currentSettings.LastNotifiedUpdateVersion = result.LatestVersion;
            settings.Save(currentSettings);

            var rid = result.PlatformRid ?? AppVersion.CurrentPlatformRid();
            notifier.ShowMessage(
                $"Trayage {result.LatestVersion} is available",
                $"Click to view the release and download the {rid} package on GitHub.",
                result.ReleaseUrl);

            logger.LogInformation("Update {Version} available for {Rid}.", result.LatestVersion, rid);
        }
        else
        {
            settings.Save(currentSettings);
        }

        return result;
    }

    internal TimeSpan NextDelay()
    {
        var current = settings.Load();
        if (!current.CheckForUpdates)
        {
            return DisabledPollDelay;
        }

        if (current.LastUpdateCheckUtc is not { } lastCheck)
        {
            return TimeSpan.Zero;
        }

        var elapsed = _timeProvider.GetUtcNow() - lastCheck;
        if (elapsed >= CheckInterval)
        {
            return TimeSpan.Zero;
        }

        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : CheckInterval - elapsed;
    }
}
