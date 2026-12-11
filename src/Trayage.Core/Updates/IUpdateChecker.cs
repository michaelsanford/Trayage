namespace Trayage.Core.Updates;

/// <summary>Checks whether a newer release of Trayage is published.</summary>
public interface IUpdateChecker
{
    Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken);
}
