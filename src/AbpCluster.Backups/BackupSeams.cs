using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AbpCluster.Backups;

/// <summary>
/// The site's time zone, which the times of day a site admin sets are in. The default reads <c>Backup:TimeZone</c>
/// (an IANA or Windows id), else UTC; a host with a site calendar of its own gives its zone.
/// </summary>
public interface IBackupTimeZone
{
    /// <summary>The zone's id, as <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> takes it.</summary>
    string TimeZone { get; }
}

internal sealed class ConfiguredBackupTimeZone(IConfiguration configuration, BackupsOptions options) : IBackupTimeZone
{
    public string TimeZone => configuration[options.Setting("TimeZone")] is { Length: > 0 } zone ? zone : "UTC";
}

/// <summary>
/// Whether a place can take backups now, beyond its settings: a place on the file system that isn't one folder shared by
/// every running server can't (another server couldn't read or prune what one wrote). The default knows of no problem;
/// a host that registers its servers' shared folders says.
/// </summary>
public interface IBackupPlaces
{
    /// <summary>Why backups to the place with <paramref name="key"/> are refused now, in words for a site admin; null when they aren't.</summary>
    string? Problem(string key);
}

internal sealed class NoBackupPlaceProblems : IBackupPlaces
{
    public string? Problem(string key) => null;
}

/// <summary>
/// Wakes the backup worker on the site's other servers when a site admin asks for a backup, so whichever is free takes
/// it at once rather than within the minute. The default does nothing (each server looks every minute); a host with a
/// way of telling its servers (PostgreSQL's NOTIFY, a bus) calls <see cref="BackupWorker.WakeHere"/> on each.
/// </summary>
public interface IBackupNudge
{
    void WakeOthers();
}

internal sealed class NoBackupNudge : IBackupNudge
{
    public void WakeOthers()
    {
    }
}

/// <summary>
/// What happens to backups that the app may want in its security log: the settings saved, a backup asked for, a download
/// link asked for, and a file downloaded with one. The default writes them to the log; a host writes its audit.
/// </summary>
public interface IBackupEvents
{
    Task SettingsSavedAsync(BackupOverviewDto saved, CancellationToken cancellationToken);

    Task RequestedAsync(BackupRunDto run, CancellationToken cancellationToken);

    Task DownloadRequestedAsync(Guid runId, BackupDownloadDto link, CancellationToken cancellationToken);

    Task DownloadedAsync(Guid runId, string file, CancellationToken cancellationToken);
}

/// <summary>The default record of backup events: the log.</summary>
public sealed class LoggedBackupEvents(ILogger<LoggedBackupEvents> logger) : IBackupEvents
{
    public Task SettingsSavedAsync(BackupOverviewDto saved, CancellationToken cancellationToken)
    {
        logger.LogInformation("Backups set: {Enabled}, at {Times}, kept {KeepDays} days, to {Destination}.",
            saved.Enabled ? "on" : "off", string.Join(", ", saved.Times), saved.KeepDays, saved.Destination);
        return Task.CompletedTask;
    }

    public Task RequestedAsync(BackupRunDto run, CancellationToken cancellationToken)
    {
        logger.LogInformation("Backup {RunId} asked for, to {Destination}.", run.Id, run.Destination);
        return Task.CompletedTask;
    }

    public Task DownloadRequestedAsync(Guid runId, BackupDownloadDto link, CancellationToken cancellationToken)
    {
        logger.LogInformation("A download link to {File} of backup {RunId} asked for, until {ExpiresAt:u}.", link.File, runId, link.ExpiresAt);
        return Task.CompletedTask;
    }

    public Task DownloadedAsync(Guid runId, string file, CancellationToken cancellationToken)
    {
        logger.LogWarning("{File} of backup {RunId} downloaded.", file, runId);
        return Task.CompletedTask;
    }
}
