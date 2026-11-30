using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AbpWebhooks.HttpApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Volo.Abp;
using Volo.Abp.Modularity;

namespace AbpWebhooks.Tests;

/// <summary>
/// AbpWebhooks.HttpApi's API document, kept in docs/openapi/abpwebhooks.json: what a host's screens generate their types
/// from (@abpjs/ui's webhooks area). A host of the HttpApi module alone serves it, at the default prefixes; making a
/// document reads the routes and never runs an action, so it needs no database. Fails when the kept copy differs, as it
/// does after any change to the API or the version; ABP_CLUSTER_UPDATE_OPENAPI=1 writes it instead.
/// </summary>
public sealed class OpenApiDocumentTests
{
    [Fact]
    public async Task The_kept_webhooks_document_is_the_one_the_API_serves()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await builder.AddApplicationAsync<WebhooksDocumentHost>();
        await using WebApplication app = builder.Build();
        await app.InitializeApplicationAsync();
        await app.StartAsync();

        JsonNode document = JsonNode.Parse(await app.GetTestClient().GetStringAsync($"/openapi/{WebhooksDocumentHost.Name}.json"))!;
        string[] paths = [.. document["paths"]!.AsObject().Select(p => p.Key)];
        Assert.Equal(18, paths.Length);
        Assert.Contains("/api/webhooks/{id}/deliveries/{deliveryId}/redeliver", paths);
        Assert.Contains("/api/webhooks/scopes/{scope}/{id}/ping", paths);
        Assert.Equal(WebhooksDocumentHost.Version, (string?)document["info"]!["version"]);

        string text = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";
        string kept = Path.Combine(RepositoryRoot(), "docs", "openapi", $"{WebhooksDocumentHost.Name}.json");
        if (Environment.GetEnvironmentVariable("ABP_CLUSTER_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            await File.WriteAllTextAsync(kept, text);
            return;
        }

        Assert.True(File.Exists(kept), $"docs/openapi/{WebhooksDocumentHost.Name}.json is missing: run the tests with ABP_CLUSTER_UPDATE_OPENAPI=1.");
        Assert.True((await File.ReadAllTextAsync(kept)).Replace("\r\n", "\n") == text,
            $"docs/openapi/{WebhooksDocumentHost.Name}.json differs from the API: run the tests with ABP_CLUSTER_UPDATE_OPENAPI=1 and commit the change, "
            + "then regenerate the screens' types from it.");
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AbpCluster.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("AbpCluster.slnx not found above the test's folder.");
    }
}

/// <summary>The webhooks' HttpApi module and nothing else, its actions as their own document, with no worker.</summary>
[DependsOn(typeof(AbpWebhooksHttpApiModule))]
public sealed class WebhooksDocumentHost : AbpModule
{
    public const string Name = "abpwebhooks";

    /// <summary>The packages' version (VersionPrefix), as the document names it.</summary>
    public static string Version => typeof(AbpWebhooksModule).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        foreach (ServiceDescriptor worker in context.Services.Where(s => s.ImplementationType == typeof(WebhookDeliveryWorker)).ToList())
        {
            context.Services.Remove(worker);
        }

        context.Services.AddOpenApi(Name, options =>
        {
            Assembly assembly = typeof(AbpWebhooksHttpApiModule).Assembly;
            options.ShouldInclude = d => d.ActionDescriptor is ControllerActionDescriptor action && action.ControllerTypeInfo.Assembly == assembly;
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Servers?.Clear(); // the kept copy doesn't depend on where it was made
                document.Info.Title = "AbpWebhooks API";
                document.Info.Version = Version;
                document.Info.Description = "AbpWebhooks.HttpApi's actions: the site's webhooks under api/webhooks and a scope's under "
                    + "api/webhooks/scopes/{scope} (a host may serve them under its own prefixes, such as api/projects/{scope}/webhooks). "
                    + "Made, changed and removed, a new secret, deliveries listed and sent again, a ping, and the events and service accounts "
                    + "an editor may choose. Errors are ABP's: { \"error\": { \"code\", \"message\", \"details\", \"data\", \"validationErrors\" } }; "
                    + "Webhooks:Invalid answers 400 and Webhooks:Forbidden 403.";
                return Task.CompletedTask;
            });
        });
    }

    public override void OnApplicationInitialization(ApplicationInitializationContext context)
    {
        IApplicationBuilder app = context.GetApplicationBuilder();
        app.UseRouting();
        app.UseConfiguredEndpoints(endpoints => endpoints.MapOpenApi());
    }
}
