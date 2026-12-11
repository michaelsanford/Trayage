namespace Trayage.Core.Updates;

/// <summary>
/// Thread-safe holder for the most recent update check outcome. UI components read from
/// here and subscribe to <see cref="Changed"/>.
/// </summary>
public sealed class UpdateState
{
    private readonly Lock _gate = new();

    private UpdateInfo? _availableUpdate;
    private UpdateCheckResult? _lastResult;
    private DateTimeOffset? _lastCheckedAtUtc;

    public event EventHandler? Changed;

    public UpdateInfo? AvailableUpdate
    {
        get { lock (_gate) return _availableUpdate; }
    }

    public UpdateCheckResult? LastResult
    {
        get { lock (_gate) return _lastResult; }
    }

    public DateTimeOffset? LastCheckedAtUtc
    {
        get { lock (_gate) return _lastCheckedAtUtc; }
    }

    public void SetResult(UpdateCheckResult result, DateTimeOffset checkedAtUtc)
    {
        lock (_gate)
        {
            _lastResult = result;
            _lastCheckedAtUtc = checkedAtUtc;

            switch (result.Status)
            {
                case UpdateCheckStatus.UpdateAvailable:
                    _availableUpdate = result.ToUpdateInfo();
                    break;
                case UpdateCheckStatus.UpToDate:
                    _availableUpdate = null;
                    break;
                case UpdateCheckStatus.Failed:
                    // Keep any previously known update visible if a later check fails offline.
                    break;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
