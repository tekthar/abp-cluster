using AbpCluster.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Volo.Abp.BlobStoring;
using Volo.Abp.Modularity;

namespace AbpCluster.Backups;

/// <summary>
/// Scheduled backups: add it to the app's <c>[DependsOn]</c>, after AbpCluster.Storage, and set
/// <see cref="BackupsOptions"/> in <c>PreConfigureServices</c>. Each place's container is set to its storage here, the
/// site's own container (<c>backups</c>) being the site's storage; an app whose <see cref="ClusterStorageOptions.StoreOf"/>
/// is its own maps <c>backups-{key}</c> to <c>backups</c> with <see cref="BackupDestinations.StoreOf"/>.
/// </summary>
[DependsOn(typeof(AbpClusterStorageModule))]
public sealed class AbpClusterBackupsModule : AbpModule
{
    public override void PreConfigureServices(ServiceConfigurationContext context) =>
        // A place's files go under backups/ there, whatever its container's name.
        PreConfigure<ClusterStorageOptions>(storage =>
        {
            Func<string, string>? theirs = storage.StoreOf;
            storage.StoreOf = container => BackupDestinations.StoreOf(container) ?? theirs?.Invoke(container) ?? StorageState.DefaultStoreOf(container);
        });

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        IConfiguration configuration = context.Services.GetConfiguration();
        BackupsOptions options = context.Services.ExecutePreConfiguredActions<BackupsOptions>();
        StorageState storage = context.Services.GetSingletonInstance<StorageState>();
        BackupDestinations destinations = new(configuration, storage, options);
        context.Services.AddSingleton(options);
        context.Services.AddSingleton(destinations);

        Configure<AbpBlobStoringOptions>(blobs =>
        {
            foreach (BackupDestination destination in destinations.All)
            {
                blobs.Containers.Configure(destination.Container, container => StorageProviders.Use(container, destination.Settings));
            }
        });

        context.Services.TryAddSingleton<BackupStore>();
        context.Services.TryAddSingleton<BackupRunner>();
        context.Services.TryAddTransient<BackupService>();
        context.Services.TryAddSingleton<IBackupTimeZone, ConfiguredBackupTimeZone>();
        context.Services.TryAddSingleton<IBackupPlaces, NoBackupPlaceProblems>();
        context.Services.TryAddSingleton<IBackupNudge, NoBackupNudge>();
        context.Services.TryAddTransient<IBackupEvents, LoggedBackupEvents>();
        if (options.RunWorker)
        {
            context.Services.AddHostedService<BackupWorker>();
        }
    }
}
