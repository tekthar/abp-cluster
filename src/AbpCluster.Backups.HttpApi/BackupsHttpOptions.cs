using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.Options;

namespace AbpCluster.Backups.HttpApi;

/// <summary>How the host serves the backups' admin API (<see cref="AbpClusterBackupsHttpApiModule"/>).</summary>
public sealed class BackupsHttpOptions
{
    /// <summary>The routes' prefix, the whole path before them: <c>api/backups</c> by default, <c>api/platform/backups</c> for a product that keeps its own.</summary>
    public string RoutePrefix { get; set; } = "api/backups";

    /// <summary>
    /// An authorization policy every action needs, such as the host's site-admin policy. Null (the default): a signed-in
    /// caller, and then the host's <see cref="IBackupRights"/> must say who may manage backups, since the default rights
    /// refuse everyone unless a policy is set.
    /// </summary>
    public string? Policy { get; set; }

    /// <summary>
    /// What saving the schedule and asking for a download link need besides (<see cref="BackupSensitiveAttribute"/>): the
    /// host adds it, such as AbpGuard's step-up (<c>action =&gt; action.Filters.Add(new StepUpAttribute(StepUpCategories.Backups))</c>).
    /// By default nothing.
    /// </summary>
    public Action<ActionModel>? Sensitive { get; set; }

    /// <summary>Anything more on every action (endpoint metadata, a filter of the host's). By default nothing.</summary>
    public Action<ActionModel>? Configure { get; set; }

    /// <summary>The actions' OpenAPI group: null (the default) for the host's own document, a name (<c>backups</c>) for a document of their own.</summary>
    public string? OpenApiGroupName { get; set; }
}

/// <summary>An action that changes the backups or hands one out (saving the schedule, a download link), for <see cref="BackupsHttpOptions.Sensitive"/>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BackupSensitiveAttribute : Attribute;

/// <summary>
/// Who may see and set the backups, ask for one and download one: the site's admins, as the host decides. A host gives its
/// own (registered after the module's), reading the signed-in caller its own way: ABP's <c>ICurrentUser</c>, a
/// permission, AbpGuard's ability.
/// </summary>
public interface IBackupRights
{
    Task<bool> MayManageAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The default: whoever passes the host's <see cref="BackupsHttpOptions.Policy"/>, which then decided. With no policy set
/// it refuses everyone, so a host that names neither a policy nor rights of its own hands backups to no one.
/// </summary>
internal sealed class PolicyBackupRights(IOptions<BackupsHttpOptions> options) : IBackupRights
{
    public Task<bool> MayManageAsync(CancellationToken cancellationToken) => Task.FromResult(options.Value.Policy is { Length: > 0 });
}
