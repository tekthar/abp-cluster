using AbpCluster.Storage;
using Microsoft.Extensions.Configuration;

namespace AbpCluster.Backups;

/// <summary>A place backups may go, as a site admin chooses among them: its key, a label, and where it is.</summary>
public sealed record BackupDestination(string Key, string Label, StorageLocation Settings)
{
    /// <summary>The blob container backups are written to there: its files under <c>backups/</c>.</summary>
    public string Container => Key == BackupDestinations.Site ? BackupDestinations.SiteContainer : BackupDestinations.ContainerPrefix + Key;

    public bool IsSite => Key == BackupDestinations.Site;
}

/// <summary>
/// Where backups may go: the site's own storage, always, and the places the server's configuration names
/// (<c>Backup:Destinations:{key}</c>, each in the shape of the storage's section, with a <c>Label</c>). Nothing else: a
/// backup holds the database's key ring, so a page can choose among these and never add one.
/// </summary>
public sealed class BackupDestinations
{
    public const string Site = "site";

    /// <summary>The site's storage's container for backups: the store <c>backups</c>, beside the app's other stores.</summary>
    public const string SiteContainer = "backups";

    /// <summary>Another place's container: <c>backups-{key}</c> (a name every storage keeps as it is), its files under <c>backups/</c> too.</summary>
    public const string ContainerPrefix = "backups-";

    public BackupDestinations(IConfiguration configuration, StorageState storage, BackupsOptions options)
    {
        string dataRoot = options.DataRootOrDefault;
        string section = options.Setting("Destinations");
        List<BackupDestination> all = [new(Site, options.SiteLabel, storage.Current)];
        foreach (IConfigurationSection place in configuration.GetSection(section).GetChildren())
        {
            string key = place.Key.Trim().ToLowerInvariant();
            if (key == Site || key.Length == 0 || key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            {
                throw new InvalidOperationException($"{section}:{place.Key}: a destination's key is letters, digits and dashes, and not \"site\".");
            }

            all.Add(new BackupDestination(key, place["Label"] is { Length: > 0 } label ? label : key,
                StorageLocation.Read(configuration, $"{section}:{place.Key}", Path.Combine(dataRoot, "backups", key))));
        }

        All = all;
        WorkFolder = Path.Combine(dataRoot, "backup-work");
    }

    public IReadOnlyList<BackupDestination> All { get; }

    /// <summary>Where a run writes its dump before saving it to its place.</summary>
    public string WorkFolder { get; }

    public BackupDestination? Find(string? key) => All.FirstOrDefault(d => d.Key == key?.Trim().ToLowerInvariant());

    /// <summary>
    /// The store a backup container's files belong to, for <see cref="ClusterStorageOptions.StoreOf"/>: <c>backups</c>
    /// for every place's container, so a place's files are under <c>backups/</c> there; null for any other container.
    /// </summary>
    public static string? StoreOf(string container) =>
        container == SiteContainer || container.StartsWith(ContainerPrefix, StringComparison.Ordinal) ? SiteContainer : null;
}
