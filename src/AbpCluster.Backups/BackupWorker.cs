using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AbpCluster.Backups;

/// <summary>
/// The backup schedule, on every server: a slot that's due is claimed once in the database (a run row unique by its
/// time); queued runs are made one at a time across servers (the cluster lock <see cref="BackupsOptions.LockName"/>); a
/// run whose server stopped beating is failed. Wakes each minute, or at once when a site admin asks for a backup.
/// </summary>
public sealed class BackupWorker(BackupStore store, BackupRunner runner, IBackupTimeZone zone, IClusterLocks locks, BackupsOptions options,
    ILogger<BackupWorker> logger) : BackgroundService
{
    private static readonly SemaphoreSlim Wake = new(0);

    // A container's process id is usually 1, so a GUID tells servers apart.
    private readonly string _node = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    /// <summary>Wakes this server's worker: a backup was asked for, here or (through the host's <see cref="IBackupNudge"/>) on another server.</summary>
    public static void WakeHere()
    {
        if (Wake.CurrentCount == 0)
        {
            Wake.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RoundAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The backup schedule's round failed; it runs again shortly");
                }

                await Wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One round: fail the runs whose server stopped, queue the slot that's due, and make what's queued (unless another server is).</summary>
    public async Task RoundAsync(CancellationToken cancellationToken)
    {
        DateTime now = DateTime.UtcNow;
        await store.FailStaleAsync(now - BackupRunner.Stale, now, "The server making it stopped before it was done.", cancellationToken);

        BackupSettings settings = await store.SettingsAsync(cancellationToken);
        // Only slots since the schedule was last set: turning backups on, or a new site, doesn't make one for a past slot.
        if (settings.Enabled && BackupSchedule.DueSlot(settings.Times, TimeZoneInfo.FindSystemTimeZoneById(zone.TimeZone), now) is { } slot
            && slot > settings.UpdatedAt && await store.ClaimSlotAsync(slot, settings.Destination, now, cancellationToken))
        {
            logger.LogInformation("Backup for {Slot:u} queued", slot);
        }

        // One run at a time on the whole site: another server holding the lock is making one.
        await using IAsyncDisposable? held = await locks.TryTakeAsync(options.LockName, cancellationToken);
        if (held is null)
        {
            return;
        }

        while (await store.ClaimNextAsync(_node, DateTime.UtcNow, cancellationToken) is { } runId)
        {
            await runner.RunAsync(runId, _node, cancellationToken);
        }
    }
}
