using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.Options;
using Volo.Abp;

namespace AbpWebhooks.HttpApi;

/// <summary>How the host serves the webhooks' admin API (<see cref="AbpWebhooksHttpApiModule"/>).</summary>
public sealed class WebhooksHttpOptions
{
    /// <summary>The site's webhooks' prefix, the whole path before them: <c>api/webhooks</c> by default.</summary>
    public string RoutePrefix { get; set; } = "api/webhooks";

    /// <summary>
    /// A scope's webhooks' prefix, with <c>{scope}</c> where the scope's key goes: <c>api/webhooks/scopes/{scope}</c> by
    /// default, <c>api/projects/{scope}/webhooks</c> for a product whose scopes are projects.
    /// </summary>
    public string ScopeRoutePrefix { get; set; } = "api/webhooks/scopes/{scope}";

    /// <summary>
    /// The policy of those who manage the site's webhooks (the host's site admins). Null (the default): the host's
    /// <see cref="IWebhookRights"/> decides, and the default rights then let no one manage them.
    /// </summary>
    public string? Policy { get; set; }

    /// <summary>Anything more on every action (endpoint metadata, a filter of the host's). By default nothing.</summary>
    public Action<ActionModel>? Configure { get; set; }

    /// <summary>The actions' OpenAPI group: null (the default) for the host's own document, a name (<c>webhooks</c>) for a document of their own.</summary>
    public string? OpenApiGroupName { get; set; }
}

/// <summary>Who may manage the site's webhooks and a scope's: the host's to say.</summary>
public interface IWebhookRights
{
    /// <summary>Whether the caller manages the site's webhooks.</summary>
    Task<bool> MayManageSiteAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The scope by the key people know it by, when the caller manages its webhooks; refuses otherwise (404 when there's
    /// none they may see, 403 when they may only see it). The default has no scopes.
    /// </summary>
    Task<Guid> ScopeAsync(string scope, CancellationToken cancellationToken) =>
        throw new UserFriendlyException("This application has no scopes with webhooks of their own.", WebhookErrorCodes.Forbidden);
}

/// <summary>
/// What a change of where data goes needs besides (making a webhook, a new secret, or a change of its address, events or
/// account): the host's step-up, such as AbpGuard's. By default nothing.
/// </summary>
public interface IWebhookStepUp
{
    Task EnsureAsync(CancellationToken cancellationToken);
}

/// <summary>The default: whoever passes the host's <see cref="WebhooksHttpOptions.Policy"/> manages the site's; no scopes.</summary>
internal sealed class PolicyWebhookRights(IOptions<WebhooksHttpOptions> options) : IWebhookRights
{
    public Task<bool> MayManageSiteAsync(CancellationToken cancellationToken) => Task.FromResult(options.Value.Policy is { Length: > 0 });
}

internal sealed class NoWebhookStepUp : IWebhookStepUp
{
    public Task EnsureAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
