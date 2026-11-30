using System.Text;
using AbpCluster.Storage;
using Microsoft.Extensions.DependencyInjection;
using Volo.Abp;

namespace AbpCluster.Backups.Tests;

/// <summary>
/// Backups on a real PostgreSQL, with a stand-in for pg_dump: the settings and their refusals, a slot claimed once, a run
/// claimed by one server, a run whose server stopped, a backup made to the site's storage and to another place
/// (encrypted, its files copied once), its failures in words, old backups pruned, and a download link that works once.
/// </summary>
[Collection("backups")]
public sealed class BackupRunTests : IAsyncLifetime
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    private readonly string _schema = Db.NewSchema();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "abp-backups-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IAbpApplicationWithInternalServiceProvider> _apps = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        ListedFiles.Files.Clear();
        foreach (IAbpApplicationWithInternalServiceProvider app in _apps)
        {
            await app.ShutdownAsync();
            app.Dispose();
        }

        await Db.DropAsync(_schema);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<IServiceProvider> StartAsync(params (string Key, string Value)[] settings)
    {
        IAbpApplicationWithInternalServiceProvider app = await BackupHost.StartAsync(_schema, _root, settings);
        _apps.Add(app);
        return app.ServiceProvider;
    }

    private Task<IServiceProvider> StartWithOffsiteAsync(params (string Key, string Value)[] more) =>
        StartAsync([("Backup:Destinations:offsite:Provider", "FileSystem"), ("Backup:Destinations:offsite:FileSystem:Path", Offsite),
            ("Backup:Destinations:offsite:Label", "Offsite disk"), .. more]);

    private string Offsite => Path.Combine(_root, "offsite");

    /// <summary>A file in a place on the file system, as ABP lays it out: <c>{path}/host/{store}/{name}</c>.</summary>
    private static string InPlace(string path, string name) => Path.Combine(path, "host", "backups", name);

    private static async Task<BackupRun> MakeAsync(IServiceProvider services)
    {
        BackupRunDto asked = await services.GetRequiredService<BackupService>().RequestAsync(Guid.NewGuid(), default);
        await ActivatorUtilities.CreateInstance<BackupWorker>(services).RoundAsync(default);
        return (await services.GetRequiredService<BackupStore>().FindRunAsync(asked.Id, default))!;
    }

    [Fact]
    public async Task The_settings_start_with_the_defaults_and_refuse_what_isnt_a_schedule()
    {
        IServiceProvider services = await StartWithOffsiteAsync();
        BackupService backups = services.GetRequiredService<BackupService>();

        BackupOverviewDto first = await backups.GetAsync(default);
        Assert.Equal((true, 7, "site", "UTC"), (first.Enabled, first.KeepDays, first.Destination, first.TimeZone));
        Assert.Equal(["02:00", "14:00"], first.Times);
        Assert.Equal(["site", "offsite"], first.Destinations.Select(d => d.Key));
        Assert.Equal("Offsite disk", first.Destinations[1].Label);
        Assert.NotNull(first.Next);
        Assert.False(first.DownloadAllowed);
        Assert.Empty(first.Runs);

        BackupOverviewDto saved = await backups.SaveAsync(new BackupSettingsInput(true, ["14:00", "3:30", "14:00"], 30, "OFFSITE"), null, default);
        Assert.Equal(["03:30", "14:00"], saved.Times);
        Assert.Equal((30, "offsite"), (saved.KeepDays, saved.Destination));

        Assert.Equal(BackupErrorCodes.NotATime,
            (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.SaveAsync(new BackupSettingsInput(true, ["2pm"], 7, "site"), null, default))).Code);
        Assert.Equal(BackupErrorCodes.NoTime,
            (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.SaveAsync(new BackupSettingsInput(true, [], 7, "site"), null, default))).Code);
        Assert.Equal(BackupErrorCodes.KeepDays,
            (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.SaveAsync(new BackupSettingsInput(true, ["02:00"], 0, "site"), null, default))).Code);
        Assert.Equal(BackupErrorCodes.UnknownDestination,
            (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.SaveAsync(new BackupSettingsInput(true, ["02:00"], 7, "cloud"), null, default))).Code);

        // Off, with no times: nothing next.
        BackupOverviewDto off = await backups.SaveAsync(new BackupSettingsInput(false, [], 7, "site"), null, default);
        Assert.Equal((false, null), (off.Enabled, off.Next));
    }

    [Fact]
    public async Task A_slot_is_claimed_once_a_run_by_one_server_and_a_run_whose_server_stopped_fails()
    {
        IServiceProvider services = await StartAsync();
        BackupStore store = services.GetRequiredService<BackupStore>();
        DateTime slot = new(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc);
        Assert.True(await store.ClaimSlotAsync(slot, "site", DateTime.UtcNow, default));
        Assert.False(await store.ClaimSlotAsync(slot, "site", DateTime.UtcNow, default));

        Guid?[] claimed = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => store.ClaimNextAsync($"server-{i}", DateTime.UtcNow, default)));
        Guid run = Assert.Single(claimed.OfType<Guid>());
        Assert.Equal(BackupRunStates.Running, (await store.FindRunAsync(run, default))!.State);
        Assert.Null(await store.ClaimNextAsync("server-9", DateTime.UtcNow, default));

        // Its server beat four minutes ago: failed, in words.
        await Db.ExecuteAsync($"""UPDATE "{_schema}".backup_runs SET "Heartbeat" = now() - interval '4 minutes'""");
        Assert.Equal(1, await store.FailStaleAsync(DateTime.UtcNow - BackupRunner.Stale, DateTime.UtcNow, "It stopped.", default));
        BackupRun failed = (await store.FindRunAsync(run, default))!;
        Assert.Equal((BackupRunStates.Failed, "It stopped."), (failed.State, failed.Error));
    }

    [Fact]
    public async Task A_backup_to_the_sites_storage_lists_the_files_and_says_how_to_restore()
    {
        IServiceProvider services = await StartAsync();
        ListedFiles.Files.Add(new StoredFile("things", "a.txt", "ab12"));
        BackupRun run = await MakeAsync(services);

        Assert.Equal((BackupRunStates.Done, 1, 0, null), (run.State, run.Files, run.FilesCopied, run.Error));
        Assert.StartsWith("backups/app-", run.Folder);
        Assert.True(run.DatabaseBytes > 5);
        string folder = InPlace(Path.Combine(_root, "site"), run.Folder!["backups/".Length..]);
        Assert.StartsWith("PGDMP-a-dump", await File.ReadAllTextAsync(Path.Combine(folder, "database.dump")));
        string readme = await File.ReadAllTextAsync(Path.Combine(folder, "README.txt"));
        Assert.StartsWith($"App backup {run.Folder["backups/app-".Length..]}\n", readme);
        Assert.Contains("encrypted: no (set Backup:EncryptionKey to encrypt the next ones)", readme);
        Assert.Contains("which are in this storage already", readme);
        Assert.Contains("\"name\": \"a.txt\"", await File.ReadAllTextAsync(Path.Combine(folder, "files.json")));
        Assert.Contains("Database saved", run.Log);
    }

    [Fact]
    public async Task A_backup_to_another_place_is_encrypted_and_copies_each_file_once()
    {
        IServiceProvider services = await StartWithOffsiteAsync(("Backup:EncryptionKey", Key));
        await services.GetRequiredService<BackupService>().SaveAsync(new BackupSettingsInput(true, ["02:00"], 7, "offsite"), null, default);
        string siteFiles = Path.Combine(_root, "site", "host", "things");
        Directory.CreateDirectory(siteFiles);
        await File.WriteAllTextAsync(Path.Combine(siteFiles, "a.txt"), "the first file");
        ListedFiles.Files.Add(new StoredFile("things", "a.txt", "ab12"));
        ListedFiles.Files.Add(new StoredFile("things", "gone.txt", null));

        BackupRun run = await MakeAsync(services);
        Assert.Equal((BackupRunStates.Done, 2, 1), (run.State, run.Files, run.FilesCopied));
        string folder = InPlace(Offsite, run.Folder!["backups/".Length..]);
        Assert.False(File.Exists(Path.Combine(folder, "database.dump")));
        byte[] sealed_ = await File.ReadAllBytesAsync(Path.Combine(folder, "database.dump.enc"));
        Assert.Equal("APPENC02", Encoding.ASCII.GetString(sealed_, 0, 8));
        using MemoryStream dump = new();
        await BackupCrypto.DecryptAsync(new MemoryStream(sealed_), dump, Convert.FromBase64String(Key), new BackupCryptoFormat("APPENC02"));
        Assert.StartsWith("PGDMP-a-dump", Encoding.ASCII.GetString(dump.ToArray()));

        string readme = await File.ReadAllTextAsync(Path.Combine(folder, "README.txt"));
        Assert.Contains("encrypted: AES-256-GCM with the server's Backup:EncryptionKey (the database and the copies of files, *.enc); decrypt with the app's own tool", readme);
        Assert.Contains("(1 copied by this run)", readme);
        Assert.True(File.Exists(InPlace(Offsite, Path.Combine("files", "things", "a.txt.enc"))));
        Assert.Contains("1 not found", run.Log);

        // The next backup finds the file there already.
        BackupRun again = await MakeAsync(services);
        Assert.Equal((BackupRunStates.Done, 0), (again.State, again.FilesCopied));
    }

    [Fact]
    public async Task A_backup_that_cant_be_made_fails_in_words()
    {
        IServiceProvider services = await StartWithOffsiteAsync(("Backup:PgDumpArguments:1", FakeDump.Fails("no-such-database")));
        BackupRun failed = await MakeAsync(services);
        Assert.Equal(BackupRunStates.Failed, failed.State);
        Assert.StartsWith("pg_dump stopped with exit code 3", failed.Error);
        Assert.Contains("no-such-database", failed.Log);

        // A dump that hangs is stopped after its time, and the run fails in words.
        IServiceProvider hanging = await StartWithOffsiteAsync(("Backup:PgDumpArguments:1", FakeDump.Sleeps(60)), ("Test:DumpTimeout", "00:00:02"));
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("pg_dump didn't finish within 2 seconds, so it was stopped.", (await MakeAsync(hanging)).Error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"stopped after {clock.Elapsed}");

        // Not a dump.
        IServiceProvider other = await StartWithOffsiteAsync(("Backup:PgDumpArguments:1", FakeDump.Writes("hello")));
        Assert.Equal("pg_dump's output isn't a dump in the custom format.", (await MakeAsync(other)).Error);

        // A place with a problem, and one the server no longer names.
        services.GetRequiredService<Places>().Problems["offsite"] = "Offsite isn't the same folder on every server.";
        await services.GetRequiredService<BackupService>().SaveAsync(new BackupSettingsInput(true, ["02:00"], 7, "offsite"), null, default);
        Assert.Equal("Offsite isn't the same folder on every server.", (await MakeAsync(services)).Error);
        IServiceProvider without = await StartAsync();
        Assert.Equal("\"offsite\" isn't a destination the server names any more: choose another in Settings › Backups.", (await MakeAsync(without)).Error);
    }

    [Fact]
    public async Task Backups_older_than_the_days_kept_are_deleted_from_where_they_went()
    {
        IServiceProvider services = await StartWithOffsiteAsync();
        await services.GetRequiredService<BackupService>().SaveAsync(new BackupSettingsInput(true, ["02:00"], 2, "offsite"), null, default);
        BackupRun old = await MakeAsync(services);
        string folder = InPlace(Offsite, old.Folder!["backups/".Length..]);
        Assert.True(File.Exists(Path.Combine(folder, "database.dump")));

        await Db.ExecuteAsync($"""UPDATE "{_schema}".backup_runs SET "CreatedAt" = now() - interval '3 days' WHERE "Id" = '{old.Id}'""");
        BackupRun kept = await MakeAsync(services);
        Assert.False(File.Exists(Path.Combine(folder, "database.dump")));
        Assert.False(File.Exists(Path.Combine(folder, "README.txt")));
        Assert.NotNull((await services.GetRequiredService<BackupStore>().FindRunAsync(old.Id, default))!.DeletedAt);
        Assert.Null((await services.GetRequiredService<BackupStore>().FindRunAsync(kept.Id, default))!.DeletedAt);
    }

    [Fact]
    public async Task A_download_link_works_once_for_the_admin_who_asked_where_the_server_allows_it()
    {
        IServiceProvider refusing = await StartAsync();
        BackupRun run = await MakeAsync(refusing);
        UserFriendlyException refused = await Assert.ThrowsAsync<UserFriendlyException>(() =>
            refusing.GetRequiredService<BackupService>().CreateDownloadAsync(run.Id, null, Guid.NewGuid(), default));
        Assert.Equal(BackupErrorCodes.DownloadNotAllowed, refused.Code);
        Assert.Equal("This server doesn't let backups be downloaded: whoever runs it can allow that (Backup:AllowDownload), or copy them from where they went.",
            refused.Message);

        IServiceProvider services = await StartAsync(("Backup:AllowDownload", "true"));
        BackupService backups = services.GetRequiredService<BackupService>();
        Guid admin = Guid.NewGuid();
        Assert.Equal(BackupErrorCodes.UnknownFile, (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.CreateDownloadAsync(run.Id, "secrets.txt", admin, default))).Code);
        Assert.Equal(BackupErrorCodes.NotFound, (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.CreateDownloadAsync(Guid.NewGuid(), null, admin, default))).Code);

        BackupDownloadDto link = await backups.CreateDownloadAsync(run.Id, null, admin, default);
        Assert.Equal("database.dump", link.File);
        Assert.Null(await backups.OpenDownloadAsync(link.Token, Guid.NewGuid(), default)); // another admin's
        BackupDownloadOpened? opened = await backups.OpenDownloadAsync(link.Token, admin, default);
        Assert.NotNull(opened);
        await using (opened!.Content)
        {
            Assert.StartsWith("PGDMP-a-dump", await new StreamReader(opened.Content).ReadToEndAsync());
        }

        Assert.Equal((run.Id, "database.dump", $"{run.Folder!["backups/".Length..]}-database.dump"), (opened.RunId, opened.File, opened.FileName));
        Assert.Null(await backups.OpenDownloadAsync(link.Token, admin, default)); // used
        Assert.Null(await backups.OpenDownloadAsync("not-a-token!", admin, default));

        // A caller the host doesn't name gets no link, and no file through one.
        Assert.Equal(BackupErrorCodes.NoCaller, (await Assert.ThrowsAsync<UserFriendlyException>(() => backups.CreateDownloadAsync(run.Id, null, Guid.Empty, default))).Code);
        BackupDownloadDto another = await backups.CreateDownloadAsync(run.Id, null, admin, default);
        Assert.Null(await backups.OpenDownloadAsync(another.Token, Guid.Empty, default));
        Assert.NotNull(await backups.OpenDownloadAsync(another.Token, admin, default));

        BackupDownloadDto late = await backups.CreateDownloadAsync(run.Id, "README.txt", admin, default);
        await Db.ExecuteAsync($"""UPDATE "{_schema}".backup_downloads SET "ExpiresAt" = now() - interval '1 second' WHERE "File" = 'README.txt'""");
        Assert.Null(await backups.OpenDownloadAsync(late.Token, admin, default));
    }
}
