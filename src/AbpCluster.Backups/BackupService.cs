using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Volo.Abp;
using Volo.Abp.BlobStoring;

namespace AbpCluster.Backups;

/// <summary>
/// What a site admin may do with backups: read them, set them, ask for one now, and, where the server allows it, download
/// one through a link that works once. Who may is the host's to decide (AbpCluster.Backups.HttpApi asks it).
/// </summary>
public sealed class BackupService(BackupStore store, BackupDestinations destinations, IBackupTimeZone zone, IBackupNudge nudge, BackupsOptions options,
    IConfiguration configuration, IBlobContainerFactory containers)
{
    /// <summary>The files of a backup a link may lead to.</summary>
    public static readonly IReadOnlyList<string> Files = ["database.dump", "files.json", "README.txt", "database.dump" + BackupCrypto.Suffix];

    /// <summary>How many of the latest runs the overview lists.</summary>
    public const int RecentRuns = 30;

    /// <summary>How long a download link works for, once.</summary>
    public static readonly TimeSpan LinkLife = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether this server lets a site admin download a backup (<c>Backup:AllowDownload</c>, off by default): a backup
    /// holds the database's key ring, so it's for whoever runs the server to allow.
    /// </summary>
    public bool DownloadAllowed => configuration.GetValue(options.Setting("AllowDownload"), false);

    public async Task<BackupOverviewDto> GetAsync(CancellationToken cancellationToken)
    {
        BackupSettings settings = await store.SettingsAsync(cancellationToken);
        List<BackupRun> runs = await store.RecentRunsAsync(RecentRuns, cancellationToken);
        string timeZone = zone.TimeZone;
        return new BackupOverviewDto(settings.Enabled, settings.Times, settings.KeepDays, settings.Destination, timeZone,
            settings.Enabled ? BackupSchedule.NextSlot(settings.Times, TimeZoneInfo.FindSystemTimeZoneById(timeZone), DateTime.UtcNow) : null,
            [.. destinations.All.Select(d => new BackupDestinationDto(d.Key, d.Label, d.Settings.Describe()))],
            [.. runs.Select(BackupRunDto.From)], DownloadAllowed);
    }

    public async Task<BackupOverviewDto> SaveAsync(BackupSettingsInput input, Guid? by, CancellationToken cancellationToken)
    {
        List<string> times = [];
        foreach (string time in input.Times ?? [])
        {
            times.Add(BackupSchedule.Normalize(time) ?? throw new UserFriendlyException($"\"{time}\" isn't a time of day: write it as 14:00.", BackupErrorCodes.NotATime));
        }

        times = [.. times.Distinct().Order(StringComparer.Ordinal)];
        if (input.Enabled && times.Count == 0)
        {
            throw new UserFriendlyException("Give backups a time of day at least, or turn them off.", BackupErrorCodes.NoTime);
        }

        if (times.Count > BackupSchedule.MaxTimes)
        {
            throw new UserFriendlyException($"Up to {BackupSchedule.MaxTimes} times a day.", BackupErrorCodes.TooManyTimes);
        }

        if (input.KeepDays is < 1 or > BackupSchedule.MaxKeepDays)
        {
            throw new UserFriendlyException($"Keep backups between 1 and {BackupSchedule.MaxKeepDays} days.", BackupErrorCodes.KeepDays);
        }

        BackupDestination destination = destinations.Find(input.Destination)
            ?? throw new UserFriendlyException(
                "That isn't a destination the server names. Backups go to the site's storage, or to a place the server's configuration adds.",
                BackupErrorCodes.UnknownDestination);

        await store.SaveSettingsAsync(new BackupSettings(input.Enabled, times, input.KeepDays, destination.Key, DateTime.UtcNow, by), cancellationToken);
        return await GetAsync(cancellationToken);
    }

    /// <summary>Asks for a backup now, to the place set; the one already waiting or running when there is one.</summary>
    public async Task<BackupRunDto> RequestAsync(Guid? by, CancellationToken cancellationToken)
    {
        if (await store.WaitingRunAsync(cancellationToken) is { } waiting)
        {
            return BackupRunDto.From(waiting);
        }

        BackupSettings settings = await store.SettingsAsync(cancellationToken);
        BackupRun run = new(Guid.NewGuid(), BackupTriggers.Manual, null, by, BackupRunStates.Queued, settings.Destination, null, DateTime.UtcNow,
            null, null, null, null, null, null, null, null, "", null);
        await store.AddRunAsync(run, cancellationToken);
        BackupWorker.WakeHere();
        nudge.WakeOthers();
        return BackupRunDto.From(run);
    }

    public async Task<BackupRunDto> GetRunAsync(Guid id, CancellationToken cancellationToken) =>
        BackupRunDto.From(await store.FindRunAsync(id, cancellationToken)
            ?? throw new UserFriendlyException("There's no such backup.", BackupErrorCodes.NotFound));

    /// <summary>A link to one file of a finished backup that's still kept, for the admin asking; refused where the server doesn't allow downloads.</summary>
    public async Task<BackupDownloadDto> CreateDownloadAsync(Guid runId, string? file, Guid by, CancellationToken cancellationToken)
    {
        // A link is for the admin who asked, so a caller the host doesn't name can't have one: every such caller would be
        // the same "nobody", and could use each other's links.
        if (by == Guid.Empty)
        {
            throw new UserFriendlyException(
                "Downloading a backup needs to know who's asking, and this server doesn't name the signed-in person (its current user has no id).",
                BackupErrorCodes.NoCaller);
        }

        if (!DownloadAllowed)
        {
            throw new UserFriendlyException(
                $"This server doesn't let backups be downloaded: whoever runs it can allow that ({options.Setting("AllowDownload")}), or copy them from where they went.",
                BackupErrorCodes.DownloadNotAllowed);
        }

        file = string.IsNullOrWhiteSpace(file) ? Files[0] : file.Trim();
        if (!Files.Contains(file))
        {
            throw new UserFriendlyException($"A backup's files are {string.Join(", ", Files)}.", BackupErrorCodes.UnknownFile);
        }

        BackupRun run = await store.FindRunAsync(runId, cancellationToken)
            ?? throw new UserFriendlyException("There's no such backup.", BackupErrorCodes.NotFound);
        if (run.State != BackupRunStates.Done || run.DeletedAt is not null || run.Folder is null || destinations.Find(run.Destination) is null)
        {
            throw new UserFriendlyException("Only a finished backup that's still kept, in a place the server still names, can be downloaded.", BackupErrorCodes.NotDownloadable);
        }

        byte[] token = RandomNumberGenerator.GetBytes(32);
        DateTime now = DateTime.UtcNow;
        DateTime expires = now + LinkLife;
        await store.AddDownloadAsync(Guid.NewGuid(), Hash(token), runId, file, by, now, expires, cancellationToken);
        return new BackupDownloadDto(System.Buffers.Text.Base64Url.EncodeToString(token), file, expires);
    }

    /// <summary>
    /// Takes a link (once, before it expires, by the admin who asked for it) and opens its file where its backup went.
    /// Null when the link isn't one, is used, has expired, or is another's, or the file isn't there any more.
    /// </summary>
    public async Task<BackupDownloadOpened?> OpenDownloadAsync(string token, Guid by, CancellationToken cancellationToken)
    {
        if (by == Guid.Empty)
        {
            return null;
        }

        byte[] raw;
        try
        {
            raw = System.Buffers.Text.Base64Url.DecodeFromChars(token);
        }
        catch (FormatException)
        {
            return null;
        }

        if (await store.TakeDownloadAsync(Hash(raw), by, DateTime.UtcNow, cancellationToken) is not { } taken
            || await store.FindRunAsync(taken.RunId, cancellationToken) is not { Folder: { } runFolder } run
            || destinations.Find(run.Destination) is not { } destination)
        {
            return null;
        }

        string folder = runFolder["backups/".Length..];
        IBlobContainer container = containers.Create(destination.Container);
        string file = taken.File;
        Stream? content = await container.GetOrNullAsync($"{folder}/{file}", cancellationToken);
        if (content is null && file == Files[0])
        {
            // An encrypted backup's dump: it downloads as it is, for the key to open.
            file += BackupCrypto.Suffix;
            content = await container.GetOrNullAsync($"{folder}/{file}", cancellationToken);
        }

        return content is null ? null : new BackupDownloadOpened(content, $"{folder}-{file}", run.Id, file);
    }

    private static string Hash(byte[] token) => Convert.ToHexStringLower(SHA256.HashData(token));
}

/// <summary>The codes a refusal carries, for a page or a script to tell them apart.</summary>
public static class BackupErrorCodes
{
    public const string Forbidden = "Backups:Forbidden";
    public const string NotFound = "Backups:NotFound";
    public const string NotATime = "Backups:NotATime";
    public const string NoTime = "Backups:NoTime";
    public const string TooManyTimes = "Backups:TooManyTimes";
    public const string KeepDays = "Backups:KeepDays";
    public const string UnknownDestination = "Backups:UnknownDestination";
    public const string DownloadNotAllowed = "Backups:DownloadNotAllowed";
    public const string NoCaller = "Backups:NoCaller";
    public const string UnknownFile = "Backups:UnknownFile";
    public const string NotDownloadable = "Backups:NotDownloadable";
    public const string LinkGone = "backup_link_gone";
}
