namespace AbpCluster.Backups;

/// <summary>Where a run is.</summary>
public static class BackupRunStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
}

/// <summary>What asked for a run: the schedule, for its slot, or a site admin.</summary>
public static class BackupTriggers
{
    public const string Schedule = "schedule";
    public const string Manual = "manual";
}

/// <summary>
/// When and where the site is backed up: one row, set by a site admin. On by default, at 02:00 and 14:00 in the site's
/// time zone, kept 7 days, to the site's own storage.
/// </summary>
public sealed record BackupSettings(bool Enabled, List<string> Times, int KeepDays, string Destination, DateTime UpdatedAt, Guid? UpdatedBy);

/// <summary>
/// One backup: asked for by the schedule (for its slot) or by a site admin, its state, where it went, how big its dump
/// was, how many files it listed and copied, and its log. Removed from its place once older than the days kept
/// (<see cref="DeletedAt"/>).
/// </summary>
public sealed record BackupRun(
    Guid Id,
    string Trigger,
    DateTime? ScheduledFor,
    Guid? RequestedBy,
    string State,
    string Destination,
    string? Folder,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? Node,
    DateTime? Heartbeat,
    long? DatabaseBytes,
    int? Files,
    int? FilesCopied,
    string? Error,
    string Log,
    DateTime? DeletedAt);

/// <summary>A place backups may go, as a site admin chooses among them: never its keys.</summary>
public sealed record BackupDestinationDto(string Key, string Label, string Where);

public sealed record BackupRunDto(Guid Id, string Trigger, string State, string Destination, string? Folder, DateTime CreatedAt, DateTime? StartedAt,
    DateTime? FinishedAt, long? DatabaseBytes, int? Files, int? FilesCopied, string? Error, string Log, bool Deleted, Guid? RequestedBy)
{
    public static BackupRunDto From(BackupRun r) => new(r.Id, r.Trigger, r.State, r.Destination, r.Folder, r.CreatedAt, r.StartedAt, r.FinishedAt,
        r.DatabaseBytes, r.Files, r.FilesCopied, r.Error, r.Log, r.DeletedAt is not null, r.RequestedBy);
}

/// <summary>
/// Backups as a site admin sees them: on or off, the times (<c>HH:mm</c>) in the site's time zone, the days kept, the
/// place and the places the server names, when the next one is, the latest runs, and whether this server lets a site
/// admin download a backup.
/// </summary>
public sealed record BackupOverviewDto(bool Enabled, List<string> Times, int KeepDays, string Destination, string TimeZone, DateTime? Next,
    List<BackupDestinationDto> Destinations, List<BackupRunDto> Runs, bool DownloadAllowed = false);

/// <summary>What a site admin sets: on or off, the times of day, the days kept and the place.</summary>
public sealed record BackupSettingsInput(bool Enabled, List<string>? Times, int KeepDays, string? Destination);

/// <summary>Which file of a backup to download: its dump by default.</summary>
public sealed record BackupDownloadInput(string? File);

/// <summary>A download link's token, for the admin who asked, until it expires; it works once.</summary>
public sealed record BackupDownloadDto(string Token, string File, DateTime ExpiresAt);

/// <summary>A download link taken: the file's content and the name to save it under, and which run and file it's of.</summary>
public sealed record BackupDownloadOpened(Stream Content, string FileName, Guid RunId, string File);

/// <summary>A backup that can't be made, in words for the admin who reads the run.</summary>
public sealed class BackupFailedException(string message) : Exception(message);
