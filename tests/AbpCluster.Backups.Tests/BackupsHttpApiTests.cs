using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AbpCluster.Backups.HttpApi;
using AbpCluster.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.Modularity;

namespace AbpCluster.Backups.Tests;

/// <summary>
/// AbpCluster.Backups.HttpApi on a small web host: under the host's prefix, behind its policy or its own rights, refusing
/// everyone when it names neither; the schedule saved and a link asked for carry the host's sensitive mark, and nothing
/// else does; a backup asked for and downloaded once through its link, every step in the host's events; a used link 410.
/// </summary>
[Collection("backups")]
public sealed class BackupsHttpApiTests : IAsyncDisposable
{
    private const string Prefix = "/api/admin/backups";
    private const string AdminPolicy = "site-admin";
    private static readonly Guid AdminId = Guid.NewGuid();

    [DependsOn(typeof(AbpClusterBackupsHttpApiModule))]
    public sealed class WebHost : AbpModule
    {
        public override void PreConfigureServices(ServiceConfigurationContext context)
        {
            IConfiguration configuration = context.Services.GetConfiguration();
            PreConfigure<BackupsOptions>(o =>
            {
                o.Schema = configuration["Test:Schema"]!;
                o.DataRoot = configuration["Test:DataRoot"];
                o.SettingsPlace = "Settings › Backups";
                o.RunWorker = false;
            });
        }

        public override void ConfigureServices(ServiceConfigurationContext context)
        {
            context.Services.AddAuthentication(TestSignIn.Name).AddScheme<AuthenticationSchemeOptions, TestSignIn>(TestSignIn.Name, null);
            context.Services.AddAuthorization(o => o.AddPolicy(AdminPolicy, p => p.RequireRole("admin")));
            context.Services.AddSingleton<Events>();
            context.Services.AddTransient<IBackupEvents>(sp => sp.GetRequiredService<Events>());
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

    /// <summary>Signed in as the <c>X-Role</c> header says (<c>admin</c>, <c>member</c>), always as the same admin, or not at all without it.</summary>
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

            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, AdminId.ToString()), new Claim(ClaimTypes.Role, role)], Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
        }
    }

    /// <summary>What the host's events heard, in order.</summary>
    public sealed class Events : IBackupEvents
    {
        public List<string> Heard { get; } = [];

        public Task SettingsSavedAsync(BackupOverviewDto saved, CancellationToken cancellationToken) => Add($"saved {string.Join(",", saved.Times)}");

        public Task RequestedAsync(BackupRunDto run, CancellationToken cancellationToken) => Add($"requested {run.Destination}");

        public Task DownloadRequestedAsync(Guid runId, BackupDownloadDto link, CancellationToken cancellationToken) => Add($"link {link.File}");

        public Task DownloadedAsync(Guid runId, string file, CancellationToken cancellationToken) => Add($"downloaded {file}");

        private Task Add(string what)
        {
            Heard.Add(what);
            return Task.CompletedTask;
        }
    }

    /// <summary>The host's addition on a sensitive action, in these tests: a header on its answer.</summary>
    private sealed class SensitiveMark : IActionFilter
    {
        public const string Header = "X-Sensitive";

        public void OnActionExecuting(ActionExecutingContext context) => context.HttpContext.Response.Headers[Header] = "yes";

        public void OnActionExecuted(ActionExecutedContext context)
        {
        }
    }

    /// <summary>A host's own rights: only a caller whose role is <c>owner</c>.</summary>
    private sealed class OwnersOnly(Microsoft.AspNetCore.Http.IHttpContextAccessor http) : IBackupRights
    {
        public Task<bool> MayManageAsync(CancellationToken cancellationToken) => Task.FromResult(http.HttpContext?.User.IsInRole("owner") == true);
    }

    private readonly string _schema = Db.NewSchema();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "abp-backups-http-tests", Guid.NewGuid().ToString("N"));
    private readonly List<WebApplication> _apps = [];

    public async ValueTask DisposeAsync()
    {
        foreach (WebApplication app in _apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        await Db.DropAsync(_schema);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<WebApplication> StartAsync(string? policy, Action<IServiceCollection>? services = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = Db.Server,
            ["Test:Schema"] = _schema,
            ["Test:DataRoot"] = _root,
            ["Storage:FileSystem:Path"] = Path.Combine(_root, "site"),
            ["Backup:PgDump"] = FakeDump.Command,
            ["Backup:PgDumpArguments:0"] = FakeDump.Flag,
            ["Backup:PgDumpArguments:1"] = FakeDump.Writes("PGDMP-over-http"),
            ["Backup:AllowDownload"] = "true",
        });
        await builder.AddApplicationAsync<WebHost>();
        builder.Services.Configure<BackupsHttpOptions>(o =>
        {
            o.RoutePrefix = Prefix;
            o.Policy = policy;
            o.OpenApiGroupName = "backups";
            o.Sensitive = action => action.Filters.Add(new SensitiveMark());
        });
        services?.Invoke(builder.Services);
        WebApplication app = builder.Build();
        await app.InitializeApplicationAsync();
        await app.StartAsync();
        _apps.Add(app);
        return app;
    }

    private static HttpClient As(WebApplication app, string? role)
    {
        HttpClient http = app.GetTestClient();
        if (role is not null)
        {
            http.DefaultRequestHeaders.Add("X-Role", role);
        }

        return http;
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString();

    [Fact]
    public async Task The_routes_are_under_the_hosts_prefix_behind_its_policy()
    {
        WebApplication app = await StartAsync(AdminPolicy);
        Assert.Equal(HttpStatusCode.Unauthorized, (await As(app, null).GetAsync(Prefix)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(app, "member").GetAsync(Prefix)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await As(app, "admin").GetAsync("/api/backups")).StatusCode);

        HttpResponseMessage read = await As(app, "admin").GetAsync(Prefix);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        BackupOverviewDto overview = (await read.Content.ReadFromJsonAsync<BackupOverviewDto>())!;
        Assert.Equal((true, "site", true), (overview.Enabled, overview.Destination, overview.DownloadAllowed));
        Assert.False(read.Headers.Contains(SensitiveMark.Header));

        HttpResponseMessage missing = await As(app, "admin").GetAsync($"{Prefix}/runs/{Guid.NewGuid()}");
        Assert.Equal((HttpStatusCode.NotFound, BackupErrorCodes.NotFound), (missing.StatusCode, await CodeOf(missing)));
    }

    [Fact]
    public async Task Without_a_policy_the_hosts_rights_decide_and_with_neither_no_one_may()
    {
        WebApplication nobody = await StartAsync(null);
        HttpResponseMessage refused = await As(nobody, "admin").GetAsync(Prefix);
        Assert.Equal((HttpStatusCode.Forbidden, BackupErrorCodes.Forbidden), (refused.StatusCode, await CodeOf(refused)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await As(nobody, null).GetAsync(Prefix)).StatusCode);

        WebApplication owners = await StartAsync(null, s =>
        {
            s.AddHttpContextAccessor();
            s.AddTransient<IBackupRights, OwnersOnly>();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await As(owners, "admin").GetAsync(Prefix)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(owners, "owner").GetAsync(Prefix)).StatusCode);
    }

    [Fact]
    public async Task A_backup_is_set_asked_for_and_downloaded_once_with_only_the_sensitive_steps_marked()
    {
        WebApplication app = await StartAsync(AdminPolicy);
        HttpClient admin = As(app, "admin");
        Events events = app.Services.GetRequiredService<Events>();

        HttpResponseMessage saved = await admin.PutAsJsonAsync(Prefix, new BackupSettingsInput(true, ["03:00"], 3, "site"));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True(saved.Headers.Contains(SensitiveMark.Header));
        HttpResponseMessage badTime = await admin.PutAsJsonAsync(Prefix, new BackupSettingsInput(true, ["noon"], 3, "site"));
        Assert.Equal((HttpStatusCode.Forbidden, BackupErrorCodes.NotATime), (badTime.StatusCode, await CodeOf(badTime)));

        HttpResponseMessage asked = await admin.PostAsync($"{Prefix}/runs", null);
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        Assert.False(asked.Headers.Contains(SensitiveMark.Header));
        BackupRunDto run = (await asked.Content.ReadFromJsonAsync<BackupRunDto>())!;
        Assert.Equal(BackupRunStates.Queued, run.State);
        await ActivatorUtilities.CreateInstance<BackupWorker>(app.Services).RoundAsync(default);
        BackupRunDto done = (await admin.GetFromJsonAsync<BackupRunDto>($"{Prefix}/runs/{run.Id}"))!;
        Assert.Equal(BackupRunStates.Done, done.State);

        HttpResponseMessage linked = await admin.PostAsJsonAsync($"{Prefix}/runs/{run.Id}/downloads", new BackupDownloadInput(null));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.True(linked.Headers.Contains(SensitiveMark.Header));
        BackupDownloadDto link = (await linked.Content.ReadFromJsonAsync<BackupDownloadDto>())!;

        HttpResponseMessage file = await admin.GetAsync($"{Prefix}/downloads/{link.Token}");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.False(file.Headers.Contains(SensitiveMark.Header));
        Assert.StartsWith("PGDMP-over-http", await file.Content.ReadAsStringAsync());
        Assert.Equal($"{done.Folder!["backups/".Length..]}-database.dump", file.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        HttpResponseMessage again = await admin.GetAsync($"{Prefix}/downloads/{link.Token}");
        JsonElement gone = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal((HttpStatusCode.Gone, BackupErrorCodes.LinkGone), (again.StatusCode, gone.GetProperty("code").GetString()));
        Assert.Equal("This download link has been used, has expired, or isn't yours: ask for another in Settings › Backups.", gone.GetProperty("message").GetString());

        Assert.Equal(["saved 03:00", "requested site", "link database.dump", "downloaded database.dump"], events.Heard);
    }
}
