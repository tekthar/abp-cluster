using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AbpWebhooks.HttpApi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Volo.Abp;
using Volo.Abp.Data;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Entities;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.PostgreSql;
using Volo.Abp.Modularity;

namespace AbpWebhooks.Tests;

/// <summary>
/// The webhooks' definitions and their API (0.9.0) on a web host and PostgreSQL, the table mapped as a product made it (a
/// project's column): the site's and a scope's made, changed with the step-up only when data would go elsewhere, their
/// secret replaced, pinged, their deliveries listed and sent again, removed; who may do what; and the sender reading
/// where to send from the table under the host's own Data Protection purpose. Needs PostgreSQL, as the queue's tests do.
/// </summary>
[Collection("webhook definitions")]
public sealed class WebhookDefinitionsTests : IAsyncLifetime
{
    private static readonly string Server =
        Environment.GetEnvironmentVariable("ABP_CLUSTER_TEST_POSTGRES") is { Length: > 0 } server ? server : "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    private static readonly Guid Robot = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid Outsider = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid Acme = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

    private readonly string _database = "abp_webhook_defs_" + Guid.NewGuid().ToString("N")[..12];
    private readonly Recorded _recorded = new();
    private WebApplication _app = null!;

    [ReplaceDbContext(typeof(IWebhooksDbContext), typeof(IWebhookDefinitionsDbContext))]
    [ConnectionStringName("Default")]
    public sealed class SiteDbContext(DbContextOptions<SiteDbContext> options) : AbpDbContext<SiteDbContext>(options), IWebhooksDbContext, IWebhookDefinitionsDbContext
    {
        public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();

        public DbSet<Webhook> Webhooks => Set<Webhook>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.ConfigureWebhooks("webhooks", "projects", scopeColumn: "ProjectId");
            builder.ConfigureWebhookDeliveries(schema: "projects", columns: new("ProjectId", "RecordId", "RecordKey"));
        }
    }

    /// <summary>What the host's seams heard: the step-ups asked, and the audit.</summary>
    public sealed class Recorded
    {
        public int StepUps;
        public List<string> Audit { get; } = [];
    }

    public sealed class Actors : IWebhookActors
    {
        public Task<WebhookActor?> ServiceAccountAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(id == Robot ? new WebhookActor(Robot, "robot", "Robot") : id == Outsider ? new WebhookActor(Outsider, "outsider", "Outsider") : null);

        public Task<bool> MayReadAsync(Guid accountId, Guid scopeId, CancellationToken cancellationToken) => Task.FromResult(accountId == Robot && scopeId == Acme);

        public Task<IReadOnlyList<WebhookActor>> OfferedAsync(Guid? scopeId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WebhookActor>>(scopeId is null ? [new(Robot, "robot", "Robot"), new(Outsider, "outsider", "Outsider")] : [new(Robot, "robot", "Robot")]);

        public Task<IReadOnlyDictionary<Guid, string>> UsernamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(ids.Where(i => i == Robot || i == Outsider).ToDictionary(i => i, i => i == Robot ? "robot" : "outsider"));
    }

    public sealed class Events : IWebhookEvents
    {
        public IReadOnlyList<string> Offered(Guid? scopeId) => scopeId is null ? ["record.created", "record.updated", "asset.created"] : ["record.created", "record.updated"];
    }

    public sealed class Audit(Recorded recorded) : IWebhookAudit
    {
        public Task WriteAsync(string type, Guid webhookId, string name, object? details, CancellationToken cancellationToken)
        {
            lock (recorded.Audit)
            {
                recorded.Audit.Add(type);
            }

            return Task.CompletedTask;
        }
    }

    public sealed class StepUp(Recorded recorded) : IWebhookStepUp
    {
        public Task EnsureAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref recorded.StepUps);
            return Task.CompletedTask;
        }
    }

    /// <summary>The site's to admins; the scope "acme" to admins and its own managers; any other is not found.</summary>
    public sealed class Rights(Microsoft.AspNetCore.Http.IHttpContextAccessor http) : IWebhookRights
    {
        private string Role => http.HttpContext!.User.FindFirstValue(ClaimTypes.Role) ?? "";

        public Task<bool> MayManageSiteAsync(CancellationToken cancellationToken) => Task.FromResult(Role == "admin");

        public Task<Guid> ScopeAsync(string scope, CancellationToken cancellationToken) =>
            scope != "acme" ? throw new EntityNotFoundException("There's no such project.")
            : Role is "admin" or "acme-admin" ? Task.FromResult(Acme)
            : throw new UserFriendlyException("Only the project's admins change its webhooks.", WebhookErrorCodes.Forbidden);
    }

    [DependsOn(typeof(AbpWebhooksHttpApiModule), typeof(AbpEntityFrameworkCorePostgreSqlModule), typeof(Volo.Abp.Autofac.AbpAutofacModule))]
    public sealed class SiteHost : AbpModule
    {
        public override void ConfigureServices(ServiceConfigurationContext context)
        {
            context.Services.AddAbpDbContext<SiteDbContext>(o =>
            {
                o.ReplaceDbContext<IWebhooksDbContext>();
                o.ReplaceDbContext<IWebhookDefinitionsDbContext>();
            });
            Configure<AbpDbContextOptions>(o => o.UseNpgsql());
            context.Services.AddHttpContextAccessor();
            context.Services.AddDataProtection();
            context.Services.AddWebhookDefinitions(o => o.SecretPurpose = "Product.Webhooks.v1");
            context.Services.AddAuthentication(TestSignIn.Name).AddScheme<AuthenticationSchemeOptions, TestSignIn>(TestSignIn.Name, null);
            context.Services.AddAuthorization(o => o.AddPolicy("site-admin", p => p.RequireRole("admin")));
        }

        public override void OnApplicationInitialization(ApplicationInitializationContext context)
        {
            IApplicationBuilder app = context.GetApplicationBuilder();
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseConfiguredEndpoints();
        }
    }

    /// <summary>Signed in with the <c>X-Role</c> header's role, or not at all without it.</summary>
    public sealed class TestSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-Role"].ToString() is not { Length: > 0 } role)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, "00000000-0000-0000-0000-0000000000a1"), new Claim(ClaimTypes.Role, role)], Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
        }
    }

    public async Task InitializeAsync()
    {
        await using (NpgsqlConnection connection = new($"{Server};Database=postgres"))
        {
            await connection.OpenAsync();
            await using NpgsqlCommand create = new($"CREATE DATABASE \"{_database}\"", connection);
            await create.ExecuteNonQueryAsync();
        }

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Host.UseAutofac();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = $"{Server};Database={_database}" });
        await builder.AddApplicationAsync<SiteHost>();
        builder.Services.AddSingleton(_recorded);
        builder.Services.AddTransient<IWebhookActors, Actors>();
        builder.Services.AddTransient<IWebhookEvents, Events>();
        builder.Services.AddTransient<IWebhookAudit, Audit>();
        builder.Services.AddTransient<IWebhookStepUp, StepUp>();
        builder.Services.AddTransient<IWebhookRights, Rights>();
        builder.Services.Configure<WebhooksHttpOptions>(o =>
        {
            o.Policy = "site-admin";
            o.ScopeRoutePrefix = "api/projects/{scope}/webhooks";
        });
        // The worker would try the test's addresses: these tests look at the queue, not at sending.
        foreach (ServiceDescriptor worker in builder.Services.Where(s => s.ImplementationType == typeof(WebhookDeliveryWorker)).ToList())
        {
            builder.Services.Remove(worker);
        }

        _app = builder.Build();
        await _app.InitializeApplicationAsync();
        await using (AsyncServiceScope scope = _app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SiteDbContext>().Database.EnsureCreatedAsync();
        }

        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using NpgsqlConnection connection = new($"{Server};Database=postgres");
        await connection.OpenAsync();
        await using NpgsqlCommand drop = new($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private HttpClient As(string? role)
    {
        HttpClient http = _app.GetTestClient();
        if (role is not null)
        {
            http.DefaultRequestHeaders.Add("X-Role", role);
        }

        return http;
    }

    private static object Input(string url = "https://receiver.test/hooks", Guid? actAs = null, string[]? events = null, string name = " Orders feed ") =>
        new { name, url, events = events ?? ["record.created"], actAs = actAs ?? Robot, enabled = true, names = new Dictionary<string, string> { ["ar"] = "تغذية الطلبات" } };

    [Fact]
    public async Task An_admin_makes_changes_tries_and_removes_a_sites_webhook_with_the_step_up_only_where_data_would_go_elsewhere()
    {
        HttpClient admin = As("admin");
        Assert.Equal("[]", await admin.GetStringAsync("/api/webhooks"));
        Assert.Equal(["record.created", "record.updated", "asset.created"], (await admin.GetFromJsonAsync<string[]>("/api/webhooks/events"))!);
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/webhooks/accounts")).GetArrayLength());

        // Made: its secret once, the step-up asked, tidy.
        HttpResponseMessage made = await admin.PostAsJsonAsync("/api/webhooks", Input());
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        JsonElement created = await made.Content.ReadFromJsonAsync<JsonElement>();
        string secret = created.GetProperty("secret").GetString()!;
        JsonElement hook = created.GetProperty("webhook");
        Guid id = hook.GetProperty("id").GetGuid();
        Assert.StartsWith("whsec_", secret);
        Assert.Equal(("Orders feed", "robot", JsonValueKind.Null, 1), (hook.GetProperty("name").GetString(), hook.GetProperty("actAsName").GetString(),
            hook.GetProperty("scopeId").ValueKind, _recorded.StepUps));
        Assert.Equal("تغذية الطلبات", hook.GetProperty("names").GetProperty("ar").GetString());
        Assert.DoesNotContain(secret, await admin.GetStringAsync("/api/webhooks"));

        // The sender reads where to send and the secret from the table, under the host's own purpose.
        await using (AsyncServiceScope scope = _app.Services.CreateAsyncScope())
        {
            WebhookEndpoint endpoint = (await scope.ServiceProvider.GetRequiredService<IWebhookEndpoints>().FindAsync(id, default))!;
            Assert.Equal(("https://receiver.test/hooks", secret, true), (endpoint.Url, endpoint.Secret, endpoint.Enabled));
        }

        // Renamed or switched off: no step-up. Another address: the step-up.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/webhooks/{id}", Input(name: "Orders"))).StatusCode);
        Assert.Equal(1, _recorded.StepUps);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/webhooks/{id}", Input(url: "https://elsewhere.test/hooks", name: "Orders"))).StatusCode);
        Assert.Equal(2, _recorded.StepUps);

        // A new secret: the step-up, and the old one stops.
        string second = (await (await admin.PostAsync($"/api/webhooks/{id}/secret", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        Assert.NotEqual(secret, second);
        Assert.Equal(3, _recorded.StepUps);

        // A ping is queued, listed, readable and sent again as another delivery.
        JsonElement ping = await (await admin.PostAsync($"/api/webhooks/{id}/ping", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("ping", "queued"), (ping.GetProperty("event").GetString(), ping.GetProperty("status").GetString()));
        Guid pingId = ping.GetProperty("id").GetGuid();
        JsonElement page = await admin.GetFromJsonAsync<JsonElement>($"/api/webhooks/{id}/deliveries");
        Assert.Equal(1, page.GetProperty("total").GetInt64());
        string payload = (await admin.GetFromJsonAsync<JsonElement>($"/api/webhooks/{id}/deliveries/{pingId}")).GetProperty("payload").GetString()!;
        Assert.Equal("ping", JsonDocument.Parse(payload).RootElement.GetProperty("event").GetString());
        JsonElement again = await (await admin.PostAsync($"/api/webhooks/{id}/deliveries/{pingId}/redeliver", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(pingId, again.GetProperty("redeliveryOf").GetGuid());
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>($"/api/webhooks/{id}")).GetProperty("queued").GetInt32());

        // Removed with its deliveries.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/webhooks/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/webhooks/{id}")).StatusCode);
        Assert.Equal(["webhook.created", "webhook.updated", "webhook.updated", "webhook.secret-rotated", "webhook.deleted"], _recorded.Audit);
    }

    [Fact]
    public async Task What_is_wrong_is_refused_and_only_admins_reach_the_sites()
    {
        HttpClient admin = As("admin");
        foreach (object bad in new[]
                 {
                     Input(name: " "), Input(url: "ftp://receiver.test"), Input(url: "not a url"), Input(events: []), Input(events: ["record.deleted"]),
                     Input(actAs: Guid.NewGuid()),
                 })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/webhooks", bad)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await As(null).GetAsync("/api/webhooks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As("user").GetAsync("/api/webhooks")).StatusCode);
        Assert.Equal("[]", await admin.GetStringAsync("/api/webhooks"));
    }

    [Fact]
    public async Task A_scopes_webhooks_are_its_own_read_as_an_account_that_reads_it()
    {
        HttpClient manager = As("acme-admin");
        Assert.Equal(["record.created", "record.updated"], (await manager.GetFromJsonAsync<string[]>("/api/projects/acme/webhooks/events"))!);
        Assert.Equal(1, (await manager.GetFromJsonAsync<JsonElement>("/api/projects/acme/webhooks/accounts")).GetArrayLength());

        // An account that can't read the project is refused; one that can is taken.
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync("/api/projects/acme/webhooks", Input(actAs: Outsider))).StatusCode);
        JsonElement made = await (await manager.PostAsJsonAsync("/api/projects/acme/webhooks", Input())).Content.ReadFromJsonAsync<JsonElement>();
        Guid id = made.GetProperty("webhook").GetProperty("id").GetGuid();
        Assert.Equal(Acme, made.GetProperty("webhook").GetProperty("scopeId").GetGuid());

        // It's the project's alone: not the site's, and not another scope's.
        Assert.Equal("[]", await As("admin").GetStringAsync("/api/webhooks"));
        Assert.Equal(HttpStatusCode.NotFound, (await As("admin").GetAsync($"/api/webhooks/{id}")).StatusCode);
        Assert.Equal(1, (await manager.GetFromJsonAsync<JsonElement>("/api/projects/acme/webhooks")).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync("/api/projects/other/webhooks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As("user").GetAsync("/api/projects/acme/webhooks")).StatusCode);

        // The table keeps the product's column for the scope.
        await using AsyncServiceScope scope = _app.Services.CreateAsyncScope();
        SiteDbContext db = scope.ServiceProvider.GetRequiredService<SiteDbContext>();
        Assert.Equal("ProjectId", db.Model.FindEntityType(typeof(Webhook))!.FindProperty(nameof(Webhook.ScopeId))!.GetColumnName());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM projects.webhooks WHERE \"ProjectId\" = {0}", Acme).SingleAsync());
    }
}
