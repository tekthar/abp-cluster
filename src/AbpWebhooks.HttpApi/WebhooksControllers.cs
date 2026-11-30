using Microsoft.AspNetCore.Mvc;
using Volo.Abp;
using Volo.Abp.AspNetCore.Mvc;
using Volo.Abp.Authorization;
using Volo.Abp.Users;

namespace AbpWebhooks.HttpApi;

/// <summary>
/// What both controllers do, within the scope each resolves. Making a webhook, a new secret, or a change of its address,
/// events or account takes the host's step-up (<see cref="IWebhookStepUp"/>): it sends data out from then on.
/// </summary>
public abstract class WebhooksControllerBase(WebhookManager webhooks, IWebhookStepUp stepUp, ICurrentUser caller) : AbpControllerBase
{
    protected WebhookManager Webhooks => webhooks;

    protected Guid CallerId => caller.Id ?? throw new AbpAuthorizationException("Not signed in.");

    protected async Task<NewWebhookDto> CreateCore(Guid? scope, WebhookInput input, CancellationToken ct)
    {
        await stepUp.EnsureAsync(ct);
        return await webhooks.CreateAsync(input, scope, CallerId, ct);
    }

    protected async Task<WebhookDto> UpdateCore(Guid? scope, Guid id, WebhookInput input, CancellationToken ct)
    {
        if (await webhooks.RedirectsAsync(id, input, scope, ct))
        {
            await stepUp.EnsureAsync(ct);
        }

        return await webhooks.UpdateAsync(id, input, scope, ct);
    }

    protected async Task<NewWebhookDto> RotateCore(Guid? scope, Guid id, CancellationToken ct)
    {
        await stepUp.EnsureAsync(ct);
        return await webhooks.RotateSecretAsync(id, scope, ct);
    }
}

/// <summary>The site's webhooks (under <see cref="WebhooksHttpOptions.RoutePrefix"/>): events from every scope their service account may read.</summary>
[Route("")]
public class SiteWebhooksController(WebhookManager webhooks, IWebhookStepUp stepUp, ICurrentUser caller, IWebhookRights rights)
    : WebhooksControllerBase(webhooks, stepUp, caller)
{
    [HttpGet]
    public async Task<List<WebhookDto>> List(CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await Webhooks.ListAsync(null, ct);
    }

    /// <summary>The events a site's webhook may send.</summary>
    [HttpGet("events")]
    public async Task<IReadOnlyList<string>> Events(CancellationToken ct)
    {
        await EnsureAsync(ct);
        return Webhooks.Events(null);
    }

    /// <summary>The service accounts a site's webhook may act as.</summary>
    [HttpGet("accounts")]
    public async Task<List<WebhookAccountDto>> Accounts(CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await Webhooks.AccountsAsync(null, ct);
    }

    [HttpGet("{id:guid}")]
    public async Task<WebhookDto> Get(Guid id, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await Webhooks.GetAsync(id, null, ct);
    }

    [HttpPost]
    public async Task<NewWebhookDto> Create([FromBody] WebhookInput input, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await CreateCore(null, input, ct);
    }

    [HttpPut("{id:guid}")]
    public async Task<WebhookDto> Update(Guid id, [FromBody] WebhookInput input, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await UpdateCore(null, id, input, ct);
    }

    [HttpDelete("{id:guid}")]
    public async Task<NoContentResult> Delete(Guid id, CancellationToken ct)
    {
        await EnsureAsync(ct);
        await Webhooks.DeleteAsync(id, null, ct);
        return NoContent();
    }

    /// <summary>A new signing secret, shown once; the old one stops working at once.</summary>
    [HttpPost("{id:guid}/secret")]
    public async Task<NewWebhookDto> RotateSecret(Guid id, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await RotateCore(null, id, ct);
    }

    [HttpGet("{id:guid}/deliveries")]
    public async Task<WebhookDeliveryPageDto> Deliveries(Guid id, [FromQuery] int skip = 0, [FromQuery] int take = 25, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        return await Webhooks.DeliveriesAsync(id, null, skip, take, ct);
    }

    [HttpGet("{id:guid}/deliveries/{deliveryId:guid}")]
    public async Task<WebhookDeliveryDetailDto> Delivery(Guid id, Guid deliveryId, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await Webhooks.DeliveryAsync(id, deliveryId, null, ct);
    }

    /// <summary>Sends a delivery's payload again, as a new delivery.</summary>
    [HttpPost("{id:guid}/deliveries/{deliveryId:guid}/redeliver")]
    public async Task<WebhookDeliveryDto> Redeliver(Guid id, Guid deliveryId, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await Webhooks.RedeliverAsync(id, deliveryId, null, ct);
    }

    /// <summary>Sends a ping, to try the address and the receiver's signature check.</summary>
    [HttpPost("{id:guid}/ping")]
    public async Task<WebhookDeliveryDto> Ping(Guid id, CancellationToken ct)
    {
        await EnsureAsync(ct);
        return await Webhooks.PingAsync(id, null, ct);
    }

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (!await rights.MayManageSiteAsync(ct))
        {
            throw new UserFriendlyException("Only the site's admins see and change its webhooks.", WebhookErrorCodes.Forbidden);
        }
    }
}

/// <summary>A scope's webhooks (under <see cref="WebhooksHttpOptions.ScopeRoutePrefix"/>, a project's, say), for its managers.</summary>
[Route("")]
public class ScopeWebhooksController(WebhookManager webhooks, IWebhookStepUp stepUp, ICurrentUser caller, IWebhookRights rights)
    : WebhooksControllerBase(webhooks, stepUp, caller)
{
    [HttpGet]
    public async Task<List<WebhookDto>> List([FromRoute] string scope, CancellationToken ct) =>
        await Webhooks.ListAsync(await rights.ScopeAsync(scope, ct), ct);

    /// <summary>The events a scope's webhook may send.</summary>
    [HttpGet("events")]
    public async Task<IReadOnlyList<string>> Events([FromRoute] string scope, CancellationToken ct) =>
        Webhooks.Events(await rights.ScopeAsync(scope, ct));

    /// <summary>The service accounts a scope's webhook may act as: those that may read the scope.</summary>
    [HttpGet("accounts")]
    public async Task<List<WebhookAccountDto>> Accounts([FromRoute] string scope, CancellationToken ct) =>
        await Webhooks.AccountsAsync(await rights.ScopeAsync(scope, ct), ct);

    [HttpGet("{id:guid}")]
    public async Task<WebhookDto> Get([FromRoute] string scope, Guid id, CancellationToken ct) =>
        await Webhooks.GetAsync(id, await rights.ScopeAsync(scope, ct), ct);

    [HttpPost]
    public async Task<NewWebhookDto> Create([FromRoute] string scope, [FromBody] WebhookInput input, CancellationToken ct) =>
        await CreateCore(await rights.ScopeAsync(scope, ct), input, ct);

    [HttpPut("{id:guid}")]
    public async Task<WebhookDto> Update([FromRoute] string scope, Guid id, [FromBody] WebhookInput input, CancellationToken ct) =>
        await UpdateCore(await rights.ScopeAsync(scope, ct), id, input, ct);

    [HttpDelete("{id:guid}")]
    public async Task<NoContentResult> Delete([FromRoute] string scope, Guid id, CancellationToken ct)
    {
        await Webhooks.DeleteAsync(id, await rights.ScopeAsync(scope, ct), ct);
        return NoContent();
    }

    /// <summary>A new signing secret, shown once; the old one stops working at once.</summary>
    [HttpPost("{id:guid}/secret")]
    public async Task<NewWebhookDto> RotateSecret([FromRoute] string scope, Guid id, CancellationToken ct) =>
        await RotateCore(await rights.ScopeAsync(scope, ct), id, ct);

    [HttpGet("{id:guid}/deliveries")]
    public async Task<WebhookDeliveryPageDto> Deliveries([FromRoute] string scope, Guid id, [FromQuery] int skip = 0, [FromQuery] int take = 25, CancellationToken ct = default) =>
        await Webhooks.DeliveriesAsync(id, await rights.ScopeAsync(scope, ct), skip, take, ct);

    [HttpGet("{id:guid}/deliveries/{deliveryId:guid}")]
    public async Task<WebhookDeliveryDetailDto> Delivery([FromRoute] string scope, Guid id, Guid deliveryId, CancellationToken ct) =>
        await Webhooks.DeliveryAsync(id, deliveryId, await rights.ScopeAsync(scope, ct), ct);

    /// <summary>Sends a delivery's payload again, as a new delivery.</summary>
    [HttpPost("{id:guid}/deliveries/{deliveryId:guid}/redeliver")]
    public async Task<WebhookDeliveryDto> Redeliver([FromRoute] string scope, Guid id, Guid deliveryId, CancellationToken ct) =>
        await Webhooks.RedeliverAsync(id, deliveryId, await rights.ScopeAsync(scope, ct), ct);

    /// <summary>Sends a ping, to try the address and the receiver's signature check.</summary>
    [HttpPost("{id:guid}/ping")]
    public async Task<WebhookDeliveryDto> Ping([FromRoute] string scope, Guid id, CancellationToken ct) =>
        await Webhooks.PingAsync(id, await rights.ScopeAsync(scope, ct), ct);
}
