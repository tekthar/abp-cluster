using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Volo.Abp;
using Volo.Abp.AspNetCore.Mvc;
using Volo.Abp.Uow;
using Volo.Abp.Users;

namespace AbpCluster.Backups.HttpApi;

/// <summary>
/// Backups, for site admins: when they run, how long they're kept and where among the places the server names, the
/// latest runs, and one now. Nothing here adds a place: a backup holds the database's key ring, so an operator names the
/// places, and copies backups from where they went unless the server lets an admin download one. No transaction is held
/// open around a request: the tables are the package's own, written as each step happens.
/// </summary>
[Route("")]
[UnitOfWork(isTransactional: false)]
// The caller comes in through the constructor: AbpControllerBase's own CurrentUser needs property injection (Autofac), which a host may not have.
public class BackupsController(BackupService backups, IBackupEvents events, IBackupRights rights, BackupsOptions options, ICurrentUser caller)
    : AbpControllerBase
{
    [HttpGet]
    public async Task<BackupOverviewDto> Get(CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        return await backups.GetAsync(cancellationToken);
    }

    /// <summary>Turns backups on or off, and sets their times, the days kept and the place.</summary>
    [HttpPut, BackupSensitive]
    public async Task<BackupOverviewDto> Save([FromBody] BackupSettingsInput input, CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        BackupOverviewDto saved = await backups.SaveAsync(input, caller.Id, cancellationToken);
        await events.SettingsSavedAsync(saved, cancellationToken);
        return saved;
    }

    /// <summary>Asks for a backup now; the one already waiting or running when there is one.</summary>
    [HttpPost("runs")]
    public async Task<BackupRunDto> Run(CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        BackupRunDto run = await backups.RequestAsync(caller.Id, cancellationToken);
        await events.RequestedAsync(run, cancellationToken);
        return run;
    }

    [HttpGet("runs/{id:guid}")]
    public async Task<BackupRunDto> GetRun(Guid id, CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        return await backups.GetRunAsync(id, cancellationToken);
    }

    /// <summary>
    /// A link to download one file of a backup (its dump by default), where the server allows it
    /// (<c>Backup:AllowDownload</c>): for the admin asking, once, within five minutes.
    /// </summary>
    [HttpPost("runs/{id:guid}/downloads"), BackupSensitive]
    public async Task<BackupDownloadDto> RequestDownload(Guid id, [FromBody] BackupDownloadInput? input, CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        BackupDownloadDto link = await backups.CreateDownloadAsync(id, input?.File, caller.Id ?? Guid.Empty, cancellationToken);
        await events.DownloadRequestedAsync(id, link, cancellationToken);
        return link;
    }

    /// <summary>The file a link leads to, streamed from where its backup went; the link is used up as the download starts.</summary>
    [HttpGet("downloads/{token}")]
    [ProducesResponseType(typeof(Stream), StatusCodes.Status200OK, "application/octet-stream")]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<IActionResult> Download(string token, CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken);
        // Opened by the browser rather than the page's code, so it says so plainly (410), not through ABP's error page.
        if (await backups.OpenDownloadAsync(token, caller.Id ?? Guid.Empty, cancellationToken) is not { } opened)
        {
            return StatusCode(StatusCodes.Status410Gone, new
            {
                error = new
                {
                    code = BackupErrorCodes.LinkGone,
                    message = $"This download link has been used, has expired, or isn't yours: ask for another in {options.SettingsPlace}.",
                },
            });
        }

        await events.DownloadedAsync(opened.RunId, opened.File, cancellationToken);
        return File(opened.Content, "application/octet-stream", opened.FileName);
    }

    private async Task EnsureAsync(CancellationToken cancellationToken)
    {
        if (!await rights.MayManageAsync(cancellationToken))
        {
            throw new UserFriendlyException("Only the site's admins see and set its backups.", BackupErrorCodes.Forbidden);
        }
    }
}
