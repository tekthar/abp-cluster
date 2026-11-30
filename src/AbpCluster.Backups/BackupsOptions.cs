using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace AbpCluster.Backups;

/// <summary>
/// What the app tells its backups, in its module's <c>PreConfigureServices</c>:
/// <c>PreConfigure&lt;BackupsOptions&gt;(o =&gt; o.Schema = "platform")</c>. What an operator sets (the places backups may
/// go, the key, whether downloads are allowed, <c>pg_dump</c>'s command) is read from configuration under
/// <see cref="Section"/>; what a site admin sets (on or off, the times, the days kept, the place) is in the database.
/// </summary>
public sealed partial class BackupsOptions
{
    public const string DefaultSection = "Backup";

    /// <summary>The configuration section the operator's settings are read from: <c>Backup:Destinations</c>, <c>Backup:EncryptionKey</c>...</summary>
    public string Section { get; set; } = DefaultSection;

    /// <summary>The database backed up and holding the backups' tables. Unset: the connection string named <see cref="ConnectionStringName"/>.</summary>
    public string? ConnectionString { get; set; }

    public string ConnectionStringName { get; set; } = "Default";

    /// <summary>
    /// The schema of the backups' tables (<c>backup_settings</c>, <c>backup_runs</c>, <c>backup_downloads</c>), made where
    /// they aren't. A host whose tables are already there, in the same shape, names that schema.
    /// </summary>
    public string Schema { get; set; } = "cluster";

    /// <summary>The cluster lock held while backups are made, so one server makes them at a time (after <see cref="AbpClusterOptions.KeyPrefix"/>).</summary>
    public string LockName { get; set; } = "backup";

    /// <summary>The start of a backup's folder's name: <c>backups/{FolderPrefix}{yyyyMMddTHHmmssZ}</c>.</summary>
    public string FolderPrefix { get; set; } = "backup-";

    /// <summary>The site's own storage, as a site admin reads it among the places.</summary>
    public string SiteLabel { get; set; } = "The site's storage";

    /// <summary>
    /// The folder a run writes its dump to before saving it to its place (<c>{DataRoot}/backup-work</c>), and a place on
    /// the file system names none (<c>{DataRoot}/backups/{key}</c>). Unset: <c>data</c> beside the app.
    /// </summary>
    public string? DataRoot { get; set; }

    /// <summary>Where a site admin sets the backups, as messages send them there: "Administration › Backups".</summary>
    public string SettingsPlace { get; set; } = "the backups page";

    /// <summary>The first words of a backup's <c>README.txt</c>, before its time: "Backup".</summary>
    public string ReadmeTitle { get; set; } = "Backup";

    /// <summary>How the README says to decrypt an encrypted backup's files.</summary>
    public string DecryptHint { get; set; } = "decrypt with BackupCrypto.DecryptAsync (AbpCluster.Backups) and the same key";

    /// <summary>How the README says to restore the backup, after <c>restore: </c>.</summary>
    public string RestoreHint { get; set; } =
        "copy this folder down, decrypt database.dump.enc if there is one, and pg_restore database.dump into an empty database, with the servers stopped";

    /// <summary>The encrypted files' format: what they start with, and what older ones may start with.</summary>
    public BackupCryptoFormat Encryption { get; set; } = BackupCryptoFormat.Default;

    /// <summary>
    /// How long <c>pg_dump</c> may run before the run fails and it's stopped: 6 hours. A dump that hangs (a connection
    /// that never comes, a lock it waits on) would otherwise hold the backup lock, and every backup after it, for ever.
    /// </summary>
    public TimeSpan DumpTimeout { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Whether this server runs the schedule and makes backups (<see cref="BackupWorker"/>). On.</summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>A setting's full name as this host configures it: <c>Backup:AllowDownload</c>.</summary>
    public string Setting(string key) => $"{Section}:{key}";

    /// <summary>The database these options name, from <paramref name="configuration"/>; null when there's none.</summary>
    public string? ConnectionStringFrom(IConfiguration configuration) =>
        ConnectionString is { Length: > 0 } given ? given : configuration.GetConnectionString(ConnectionStringName) is { Length: > 0 } named ? named : null;

    internal string DataRootOrDefault => Path.GetFullPath(DataRoot is { Length: > 0 } root ? root : Path.Combine(AppContext.BaseDirectory, "data"));

    /// <summary>The schema, quoted for SQL; refused when it isn't a plain lower-case name.</summary>
    internal string QuotedSchema => SchemaName().IsMatch(Schema)
        ? $"\"{Schema}\""
        : throw new InvalidOperationException($"The backups' schema \"{Schema}\" isn't a plain name (lower-case letters, digits and _).");

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex SchemaName();
}
