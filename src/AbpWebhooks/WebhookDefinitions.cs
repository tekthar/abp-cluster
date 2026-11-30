using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.Uow;

namespace AbpWebhooks;

/// <summary>How the webhooks' definitions are kept (0.9.0).</summary>
public sealed class WebhookDefinitionOptions
{
    /// <summary>
    /// The Data Protection purpose the secrets are protected under. A host that kept webhooks before keeps its own purpose,
    /// so the secrets it protected still open.
    /// </summary>
    public string SecretPurpose { get; set; } = "AbpWebhooks.Secrets.v1";

    /// <summary>The event every webhook can be sent to try its address and the receiver's signature check.</summary>
    public const string PingEvent = "ping";
}

/// <summary>What the webhooks' refusals say, for a host to answer each as it means.</summary>
public static class WebhookErrorCodes
{
    /// <summary>Something given is wrong (a name, an address, an event, an account): 400 from the HTTP API.</summary>
    public const string Invalid = "Webhooks:Invalid";

    /// <summary>The caller may not: 403 from the HTTP API.</summary>
    public const string Forbidden = "Webhooks:Forbidden";
}

/// <summary>A service account a webhook may act as.</summary>
public sealed record WebhookActor(Guid Id, string Username, string DisplayName);

/// <summary>
/// The host's accounts, as webhooks need them: a webhook is read as an active service account, and a scope's only as one
/// that may read that scope. By default there are none, so no webhook can be made until the host gives this.
/// </summary>
public interface IWebhookActors
{
    /// <summary>The account, when it's an active service account; else null.</summary>
    Task<WebhookActor?> ServiceAccountAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether the account may read the scope: a scope's webhook sends only what its account may read there.</summary>
    Task<bool> MayReadAsync(Guid accountId, Guid scopeId, CancellationToken cancellationToken);

    /// <summary>The service accounts a webhook of the scope (null: the site's) may act as, for an editor's choice.</summary>
    Task<IReadOnlyList<WebhookActor>> OfferedAsync(Guid? scopeId, CancellationToken cancellationToken);

    /// <summary>The usernames of these accounts, by id; one that's gone is left out.</summary>
    Task<IReadOnlyDictionary<Guid, string>> UsernamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>The events a webhook may send: the host's, for a scope (null: the site's, which may send more). By default none.</summary>
public interface IWebhookEvents
{
    IReadOnlyList<string> Offered(Guid? scopeId);
}

/// <summary>What happened to webhooks, for the host's security log: where data goes out, and as whom it's read.</summary>
public interface IWebhookAudit
{
    Task WriteAsync(string type, Guid webhookId, string name, object? details, CancellationToken cancellationToken);
}

/// <summary>What <see cref="IWebhookAudit"/> records.</summary>
public static class WebhookAuditTypes
{
    public const string Created = "webhook.created";
    public const string Updated = "webhook.updated";
    public const string Deleted = "webhook.deleted";
    public const string SecretRotated = "webhook.secret-rotated";
}

/// <summary>A webhook as admins see it: never its secret; with how its deliveries stand.</summary>
public sealed record WebhookDto(
    Guid Id, string Name, string Url, Guid? ScopeId, List<string> Events, Guid ActAs, string ActAsName, bool Enabled, DateTime CreatedAt, DateTime UpdatedAt,
    int Queued, int FailedLastDay, DateTime? LastSentAt)
{
    /// <summary>Its name by language for an editor: the source language's the name as written; Name is in the reader's language.</summary>
    public Dictionary<string, string> Names { get; init; } = [];
}

/// <summary>A webhook just made, or its secret just replaced: the only time the secret is shown.</summary>
public sealed record NewWebhookDto(WebhookDto Webhook, string Secret);

/// <summary>A webhook to save: its name, where it sends, which events, and the service account its payloads are read as.</summary>
public sealed record WebhookInput(string Name, string Url, List<string> Events, Guid ActAs, bool Enabled = true, Dictionary<string, string>? Names = null);

/// <summary>One delivery: what it's about (<see cref="Subject"/>, the host's word for it, such as a record's key) and every try.</summary>
public sealed record WebhookDeliveryDto(
    Guid Id, string Event, string? Subject, string Status, int Attempts, DateTime? NextAttemptAt, int? LastStatusCode, string? LastError, int? DurationMs,
    DateTime CreatedAt, DateTime? SentAt, Guid? RedeliveryOf);

public sealed record WebhookDeliveryPageDto(long Total, List<WebhookDeliveryDto> Items);

/// <summary>One delivery with the payload it sends.</summary>
public sealed record WebhookDeliveryDetailDto(WebhookDeliveryDto Delivery, string Payload);

/// <summary>A service account a webhook may act as, for an editor.</summary>
public sealed record WebhookAccountDto(Guid Id, string Username, string DisplayName);

/// <summary>
/// The webhooks: the site's and each scope's, made, changed and removed, their secret replaced, their deliveries listed and
/// sent again, and a ping to try the address. Everything is within a scope (null: the site's): a webhook of another scope
/// is not found. Who may do what, and the step-up a change of where data goes needs, are the HTTP API's to ask.
/// </summary>
public sealed class WebhookManager(
    IUnitOfWorkManager units,
    IDbContextProvider<IWebhookDefinitionsDbContext> definitions,
    IDbContextProvider<IWebhooksDbContext> deliveries,
    IDataProtectionProvider protection,
    IWebhookActors actors,
    IWebhookEvents events,
    IWebhookAudit audit,
    WebhookQueue queue,
    IOptions<WebhookDefinitionOptions> options)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private IDataProtector Protector => protection.CreateProtector(options.Value.SecretPurpose);

    public Task<List<WebhookDto>> ListAsync(Guid? scopeId, CancellationToken ct) => RunAsync(async db =>
        await DtosAsync(await db.Webhooks.AsNoTracking().Where(w => w.ScopeId == scopeId).OrderBy(w => w.Name).ToListAsync(ct), ct), ct);

    public Task<WebhookDto> GetAsync(Guid id, Guid? scopeId, CancellationToken ct) => RunAsync(async db =>
        (await DtosAsync([await LoadAsync(db, id, scopeId, ct)], ct))[0], ct);

    public async Task<NewWebhookDto> CreateAsync(WebhookInput input, Guid? scopeId, Guid createdBy, CancellationToken ct)
    {
        WebhookActor actAs = await CheckAsync(input, scopeId, ct);
        string secret = NewSecret();
        Webhook webhook = new(Guid.NewGuid(), scopeId, createdBy) { ProtectedSecret = Protector.Protect(secret) };
        Apply(webhook, input);
        WebhookDto dto = await RunAsync(async db =>
        {
            db.Webhooks.Add(webhook);
            await db.SaveChangesAsync(ct);
            return (await DtosAsync([webhook], ct))[0];
        }, ct, requiresNew: true);
        await audit.WriteAsync(WebhookAuditTypes.Created, webhook.Id, webhook.Name, new { url = webhook.Url, events = webhook.Events, actAs = actAs.Username, scope = scopeId }, ct);
        return new NewWebhookDto(dto, secret);
    }

    /// <summary>Whether saving this changes where data goes, which events or as whom it's read: a change that needs the step-up.</summary>
    public Task<bool> RedirectsAsync(Guid id, WebhookInput input, Guid? scopeId, CancellationToken ct) => RunAsync(async db =>
    {
        Webhook webhook = await LoadAsync(db, id, scopeId, ct);
        return webhook.Url != (input.Url ?? "").Trim() || webhook.ActAs != input.ActAs || !(input.Events ?? []).Order().SequenceEqual(webhook.Events.Order());
    }, ct);

    public async Task<WebhookDto> UpdateAsync(Guid id, WebhookInput input, Guid? scopeId, CancellationToken ct)
    {
        WebhookActor actAs = await CheckAsync(input, scopeId, ct);
        (WebhookDto dto, object change) = await RunAsync(async db =>
        {
            Webhook webhook = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == id && w.ScopeId == scopeId, ct) ?? throw new EntityNotFoundException(typeof(Webhook), id);
            var before = new { webhook.Url, Events = webhook.Events.ToList(), webhook.ActAs, webhook.Enabled };
            Apply(webhook, input);
            webhook.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            object change = new
            {
                url = before.Url == webhook.Url ? null : new { before = before.Url, after = webhook.Url },
                events = before.Events.Order().SequenceEqual(webhook.Events.Order()) ? null : new { before = before.Events, after = webhook.Events },
                actAs = before.ActAs == webhook.ActAs ? null : actAs.Username,
                enabled = before.Enabled == webhook.Enabled ? (bool?)null : webhook.Enabled,
            };
            return ((await DtosAsync([webhook], ct))[0], change);
        }, ct, requiresNew: true);
        await audit.WriteAsync(WebhookAuditTypes.Updated, dto.Id, dto.Name, change, ct);
        return dto;
    }

    public async Task DeleteAsync(Guid id, Guid? scopeId, CancellationToken ct)
    {
        Webhook webhook = await RunAsync(async db =>
        {
            Webhook webhook = await LoadAsync(db, id, scopeId, ct);
            IWebhooksDbContext queued = await deliveries.GetDbContextAsync();
            await queued.WebhookDeliveries.Where(d => d.WebhookId == id).ExecuteDeleteAsync(ct);
            await db.Webhooks.Where(w => w.Id == id).ExecuteDeleteAsync(ct);
            return webhook;
        }, ct, requiresNew: true, transactional: true);
        await audit.WriteAsync(WebhookAuditTypes.Deleted, webhook.Id, webhook.Name, new { url = webhook.Url }, ct);
    }

    /// <summary>A new signing secret, shown once; the old one stops working at once.</summary>
    public async Task<NewWebhookDto> RotateSecretAsync(Guid id, Guid? scopeId, CancellationToken ct)
    {
        string secret = NewSecret();
        WebhookDto dto = await RunAsync(async db =>
        {
            Webhook webhook = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == id && w.ScopeId == scopeId, ct) ?? throw new EntityNotFoundException(typeof(Webhook), id);
            webhook.ProtectedSecret = Protector.Protect(secret);
            webhook.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return (await DtosAsync([webhook], ct))[0];
        }, ct, requiresNew: true);
        await audit.WriteAsync(WebhookAuditTypes.SecretRotated, dto.Id, dto.Name, null, ct);
        return new NewWebhookDto(dto, secret);
    }

    public Task<WebhookDeliveryPageDto> DeliveriesAsync(Guid id, Guid? scopeId, int skip, int take, CancellationToken ct) => RunAsync(async db =>
    {
        await LoadAsync(db, id, scopeId, ct);
        IQueryable<WebhookDelivery> sent = (await deliveries.GetDbContextAsync()).WebhookDeliveries.AsNoTracking().Where(d => d.WebhookId == id);
        return new WebhookDeliveryPageDto(await sent.LongCountAsync(ct),
            (await sent.OrderByDescending(d => d.CreatedAt).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 100)).ToListAsync(ct)).Select(ToDto).ToList());
    }, ct);

    public Task<WebhookDeliveryDetailDto> DeliveryAsync(Guid id, Guid deliveryId, Guid? scopeId, CancellationToken ct) => RunAsync(async db =>
    {
        await LoadAsync(db, id, scopeId, ct);
        WebhookDelivery delivery = await (await deliveries.GetDbContextAsync()).WebhookDeliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deliveryId && d.WebhookId == id, ct)
            ?? throw new EntityNotFoundException(typeof(WebhookDelivery), deliveryId);
        return new WebhookDeliveryDetailDto(ToDto(delivery), delivery.Payload);
    }, ct);

    /// <summary>Sends a delivery's payload again, as a new delivery (a new id, so a receiver sees it's another try).</summary>
    public async Task<WebhookDeliveryDto> RedeliverAsync(Guid id, Guid deliveryId, Guid? scopeId, CancellationToken ct)
    {
        await RunAsync(db => LoadAsync(db, id, scopeId, ct), ct);
        WebhookDelivery again = await queue.RedeliverAsync(id, deliveryId, ct) ?? throw new EntityNotFoundException(typeof(WebhookDelivery), deliveryId);
        return ToDto(again);
    }

    /// <summary>Sends a ping, to try the address and the receiver's signature check.</summary>
    public async Task<WebhookDeliveryDto> PingAsync(Guid id, Guid? scopeId, CancellationToken ct)
    {
        Webhook webhook = await RunAsync(db => LoadAsync(db, id, scopeId, ct), ct);
        Guid deliveryId = Guid.NewGuid();
        string payload = JsonSerializer.Serialize(new { id = deliveryId, @event = WebhookDefinitionOptions.PingEvent, at = DateTime.UtcNow, webhook = new { id = webhook.Id, name = webhook.Name } }, Json);
        WebhookDelivery ping = new(deliveryId, id, WebhookDefinitionOptions.PingEvent, webhook.ScopeId, null, null, payload);
        await queue.EnqueueAsync([ping], ct);
        return ToDto(ping);
    }

    /// <summary>The events a webhook of the scope may send.</summary>
    public IReadOnlyList<string> Events(Guid? scopeId) => events.Offered(scopeId);

    /// <summary>The service accounts a webhook of the scope may act as.</summary>
    public async Task<List<WebhookAccountDto>> AccountsAsync(Guid? scopeId, CancellationToken ct) =>
        (await actors.OfferedAsync(scopeId, ct)).OrderBy(a => a.Username, StringComparer.Ordinal).Select(a => new WebhookAccountDto(a.Id, a.Username, a.DisplayName)).ToList();

    private async Task<WebhookActor> CheckAsync(WebhookInput input, Guid? scopeId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 200)
        {
            throw new UserFriendlyException("Webhook names are 1–200 characters.", WebhookErrorCodes.Invalid);
        }

        if (!Uri.TryCreate((input.Url ?? "").Trim(), UriKind.Absolute, out Uri? url) || url.Scheme is not ("http" or "https") || url.AbsoluteUri.Length > 2000)
        {
            throw new UserFriendlyException("A webhook's address is an http or https URL.", WebhookErrorCodes.Invalid);
        }

        IReadOnlyList<string> offered = events.Offered(scopeId);
        if (input.Events is not { Count: > 0 } || input.Events.Any(e => !offered.Contains(e)))
        {
            throw new UserFriendlyException(offered.Count == 0 ? "This application offers no events to send." : $"A webhook sends one or more of: {string.Join(", ", offered)}.", WebhookErrorCodes.Invalid);
        }

        WebhookActor actAs = await actors.ServiceAccountAsync(input.ActAs, ct)
            ?? throw new UserFriendlyException("A webhook acts as an active service account: its payloads hold only what that account may read.", WebhookErrorCodes.Invalid);
        if (scopeId is { } scope && !await actors.MayReadAsync(actAs.Id, scope, ct))
        {
            throw new UserFriendlyException($"{actAs.Username} can't read this; give it a role here first.", WebhookErrorCodes.Invalid);
        }

        return actAs;
    }

    private static void Apply(Webhook webhook, WebhookInput input)
    {
        webhook.Name = input.Name.Trim();
        webhook.Names = (input.Names ?? []).Where(n => !string.IsNullOrWhiteSpace(n.Value) && n.Key != AbpLanguages.LanguageChain.Current.Source)
            .ToDictionary(n => n.Key.Trim().ToLowerInvariant(), n => n.Value.Trim());
        webhook.Url = input.Url.Trim();
        webhook.Events = input.Events.Distinct().Order().ToList();
        webhook.ActAs = input.ActAs;
        webhook.Enabled = input.Enabled;
    }

    private static async Task<Webhook> LoadAsync(IWebhookDefinitionsDbContext db, Guid id, Guid? scopeId, CancellationToken ct) =>
        await db.Webhooks.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id && w.ScopeId == scopeId, ct) ?? throw new EntityNotFoundException(typeof(Webhook), id);

    private async Task<List<WebhookDto>> DtosAsync(List<Webhook> webhooks, CancellationToken ct)
    {
        List<Guid> ids = webhooks.Select(w => w.Id).ToList();
        DateTime dayAgo = DateTime.UtcNow.AddDays(-1);
        var stats = await (await deliveries.GetDbContextAsync()).WebhookDeliveries.AsNoTracking().Where(d => ids.Contains(d.WebhookId)).GroupBy(d => d.WebhookId)
            .Select(g => new
            {
                Id = g.Key,
                Queued = g.Count(d => d.Status == WebhookDeliveryStatus.Queued),
                Failed = g.Count(d => d.Status == WebhookDeliveryStatus.Failed && d.CreatedAt > dayAgo),
                LastSent = g.Max(d => d.SentAt),
            }).ToDictionaryAsync(x => x.Id, ct);
        IReadOnlyDictionary<Guid, string> names = await actors.UsernamesAsync([.. webhooks.Select(w => w.ActAs).Distinct()], ct);
        return webhooks.Select(w => new WebhookDto(w.Id, w.ShownName(), w.Url, w.ScopeId, w.Events, w.ActAs, names.GetValueOrDefault(w.ActAs) ?? "(removed)",
            w.Enabled, w.CreatedAt, w.UpdatedAt, stats.GetValueOrDefault(w.Id)?.Queued ?? 0, stats.GetValueOrDefault(w.Id)?.Failed ?? 0, stats.GetValueOrDefault(w.Id)?.LastSent)
        { Names = w.EditableNames() }).ToList();
    }

    private static WebhookDeliveryDto ToDto(WebhookDelivery d) =>
        new(d.Id, d.Event, d.Subject, d.Status, d.Attempts, d.NextAttemptAt, d.LastStatusCode, d.LastError, d.DurationMs, d.CreatedAt, d.SentAt, d.RedeliveryOf);

    private async Task<T> RunAsync<T>(Func<IWebhookDefinitionsDbContext, Task<T>> work, CancellationToken ct, bool requiresNew = false, bool transactional = false)
    {
        using IUnitOfWork uow = units.Begin(requiresNew: requiresNew, isTransactional: transactional);
        T result = await work(await definitions.GetDbContextAsync());
        await uow.CompleteAsync(ct);
        return result;
    }

    private static string NewSecret() => "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Where each webhook sends and with what secret, from the webhooks' own table: the sender's <see cref="IWebhookEndpoints"/>
/// once <see cref="WebhookDefinitionsExtensions.AddWebhookDefinitions"/> is called.
/// </summary>
public sealed class StoredWebhookEndpoints(
    IUnitOfWorkManager units, IDbContextProvider<IWebhookDefinitionsDbContext> definitions, IDataProtectionProvider protection, IOptions<WebhookDefinitionOptions> options)
    : IWebhookEndpoints
{
    public async Task<WebhookEndpoint?> FindAsync(Guid webhookId, CancellationToken cancellationToken)
    {
        using IUnitOfWork uow = units.Begin(requiresNew: true);
        IWebhookDefinitionsDbContext db = await definitions.GetDbContextAsync();
        Webhook? webhook = await db.Webhooks.AsNoTracking().FirstOrDefaultAsync(w => w.Id == webhookId, cancellationToken);
        await uow.CompleteAsync(cancellationToken);
        return webhook is null ? null
            : new WebhookEndpoint(webhook.Url, protection.CreateProtector(options.Value.SecretPurpose).Unprotect(webhook.ProtectedSecret), webhook.Enabled);
    }
}

/// <summary>The defaults: no accounts and no events, so nothing is made until the host says whom and what; no audit.</summary>
internal sealed class NoWebhookActors : IWebhookActors
{
    public Task<WebhookActor?> ServiceAccountAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<WebhookActor?>(null);

    public Task<bool> MayReadAsync(Guid accountId, Guid scopeId, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<IReadOnlyList<WebhookActor>> OfferedAsync(Guid? scopeId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<WebhookActor>>([]);

    public Task<IReadOnlyDictionary<Guid, string>> UsernamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
}

internal sealed class NoWebhookEvents : IWebhookEvents
{
    public IReadOnlyList<string> Offered(Guid? scopeId) => [];
}

internal sealed class NoWebhookAudit : IWebhookAudit
{
    public Task WriteAsync(string type, Guid webhookId, string name, object? details, CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class WebhookDefinitionsExtensions
{
    /// <summary>
    /// The webhooks' definitions (0.9.0): <see cref="WebhookManager"/>, and the sender reading where to send from the
    /// webhooks' table (<see cref="StoredWebhookEndpoints"/>, in place of the application's own). The host maps the table
    /// (<see cref="WebhookDefinitionsModel.ConfigureWebhooks"/>) and gives its <see cref="IWebhookActors"/>,
    /// <see cref="IWebhookEvents"/> and <see cref="IWebhookAudit"/>.
    /// </summary>
    public static IServiceCollection AddWebhookDefinitions(this IServiceCollection services, Action<WebhookDefinitionOptions>? configure = null)
    {
        services.AddOptions<WebhookDefinitionOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddTransient<IWebhookActors, NoWebhookActors>();
        services.TryAddTransient<IWebhookEvents, NoWebhookEvents>();
        services.TryAddTransient<IWebhookAudit, NoWebhookAudit>();
        services.TryAddTransient<WebhookManager>();
        services.Replace(ServiceDescriptor.Transient<IWebhookEndpoints, StoredWebhookEndpoints>());
        return services;
    }
}
