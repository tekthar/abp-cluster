using AbpCluster.Backups;
using AbpCluster.Storage;
using Microsoft.Extensions.Configuration;

namespace AbpCluster.Backups.Tests;

/// <summary>Scheduled backups: when a slot is due, how pg_dump is called, and the places backups may go.</summary>
public class BackupScheduleTests
{
    private static readonly TimeZoneInfo Riyadh = TimeZoneInfo.FindSystemTimeZoneById("Asia/Riyadh");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static DateTime Utc(int y, int m, int d, int h, int min) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

    [Fact]
    public void The_due_slot_is_the_latest_time_passed_in_the_site_s_zone()
    {
        // 14:30 in Riyadh (UTC+3): the 14:00 slot, which was 11:00 UTC.
        Assert.Equal(Utc(2026, 10, 20, 11, 0), BackupSchedule.DueSlot(["02:00", "14:00"], Riyadh, Utc(2026, 10, 20, 11, 30)));
        // 01:00 in Riyadh: yesterday's 14:00 is past the six hours to catch up, so nothing is due.
        Assert.Null(BackupSchedule.DueSlot(["02:00", "14:00"], Riyadh, Utc(2026, 10, 19, 22, 0)));
        // 03:00 in Riyadh: today's 02:00.
        Assert.Equal(Utc(2026, 10, 19, 23, 0), BackupSchedule.DueSlot(["14:00", "2:00"], Riyadh, Utc(2026, 10, 20, 0, 0)));
    }

    [Fact]
    public void The_next_slot_is_the_first_one_ahead_today_or_tomorrow()
    {
        Assert.Equal(Utc(2026, 10, 20, 23, 0), BackupSchedule.NextSlot(["02:00", "14:00"], Riyadh, Utc(2026, 10, 20, 11, 0)));
        Assert.Equal(Utc(2026, 10, 20, 11, 0), BackupSchedule.NextSlot(["02:00", "14:00"], Riyadh, Utc(2026, 10, 20, 10, 59)));
    }

    [Fact]
    public void A_time_the_clock_skips_runs_when_it_comes_back_and_one_it_repeats_runs_once()
    {
        // Berlin moves 02:00 to 03:00 on 29 March 2026: 02:30 doesn't happen, so the slot is 03:00 local (01:00 UTC).
        Assert.Equal(Utc(2026, 3, 29, 1, 0), BackupSchedule.DueSlot(["02:30"], Berlin, Utc(2026, 3, 29, 1, 5)));
        // It moves 03:00 back to 02:00 on 25 October 2026: 02:30 happens twice, and the slot is the first (00:30 UTC).
        Assert.Equal(Utc(2026, 10, 25, 0, 30), BackupSchedule.DueSlot(["02:30"], Berlin, Utc(2026, 10, 25, 1, 45)));
    }

    [Theory]
    [InlineData("2:00", "02:00")]
    [InlineData(" 14:05 ", "14:05")]
    [InlineData("24:00", null)]
    [InlineData("2pm", null)]
    [InlineData("", null)]
    public void Times_of_day_are_kept_as_hours_and_minutes(string given, string? kept) => Assert.Equal(kept, BackupSchedule.Normalize(given));

    [Fact]
    public void Pg_dump_gets_the_connection_in_its_environment_and_never_the_password_in_its_arguments()
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Saving:PgDump"] = "bash",
            ["Saving:PgDumpArguments:0"] = "scripts/pg_dump_compose.sh",
        }).Build();
        var start = PgDump.StartInfo(configuration, "Host=db;Port=5433;Database=app;Username=app;Password=s3cret;SSL Mode=Require", "Saving");

        Assert.Equal("bash", start.FileName);
        Assert.Equal(["scripts/pg_dump_compose.sh", "--format=custom", "--no-owner", "--no-privileges"], start.ArgumentList);
        Assert.Equal(("db", "5433", "app", "app", "s3cret", "require"),
            (start.Environment["PGHOST"], start.Environment["PGPORT"], start.Environment["PGDATABASE"], start.Environment["PGUSER"], start.Environment["PGPASSWORD"],
                start.Environment["PGSSLMODE"]));
        Assert.DoesNotContain(start.ArgumentList, a => a.Contains("s3cret", StringComparison.Ordinal));
        Assert.Equal("pg_dump", PgDump.StartInfo(new ConfigurationBuilder().Build(), "Host=db;Database=app;Username=app").FileName);
    }

    [Fact]
    public void Backups_go_to_the_site_s_storage_or_a_place_the_configuration_names()
    {
        StorageState storage = new(new StorageLocation { Provider = StorageLocation.FileSystem, FileSystemPath = "/data/blobs" }, null, new ClusterStorageOptions());
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backup:Destinations:offsite:Provider"] = "FileSystem",
            ["Backup:Destinations:offsite:FileSystem:Path"] = "/mnt/offsite",
            ["Backup:Destinations:offsite:Label"] = "The DR site's disk",
            ["Backup:Destinations:nearby:Provider"] = "FileSystem",
        }).Build();
        BackupDestinations destinations = new(configuration, storage, new BackupsOptions { DataRoot = "/data", SiteLabel = "Here" });

        // In configuration's order: by key.
        Assert.Equal(["site", "nearby", "offsite"], destinations.All.Select(d => d.Key));
        Assert.Equal(("backups", "backups-offsite", "The DR site's disk", "Here"),
            (destinations.All[0].Container, destinations.Find("OFFSITE")!.Container, destinations.Find("offsite")!.Label, destinations.All[0].Label));
        Assert.Equal(Path.GetFullPath(Path.Combine("/data", "backups", "nearby")), destinations.Find("nearby")!.Settings.FileSystemPath);
        Assert.Equal(Path.GetFullPath(Path.Combine("/data", "backup-work")), destinations.WorkFolder);
        Assert.Null(destinations.Find("elsewhere"));
        Assert.Equal("backups", BackupDestinations.StoreOf("backups-offsite"));
        Assert.Equal("backups", BackupDestinations.StoreOf("backups"));
        Assert.Null(BackupDestinations.StoreOf("attachments"));

        IConfiguration bad = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Destinations:site:Provider"] = "FileSystem" }).Build();
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => new BackupDestinations(bad, storage, new BackupsOptions()));
        Assert.StartsWith("Backup:Destinations:site:", refused.Message, StringComparison.Ordinal);
    }
}
