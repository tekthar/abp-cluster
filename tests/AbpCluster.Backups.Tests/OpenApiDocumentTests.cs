using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AbpCluster.Backups.HttpApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Volo.Abp;
using Volo.Abp.Modularity;

namespace AbpCluster.Backups.Tests;

/// <summary>
/// AbpCluster.Backups.HttpApi's API document, kept in docs/openapi/abpbackups.json: what a host's screens generate their
/// types from (@abpjs/ui's cluster area). A host of the HttpApi module alone serves it, at the default prefix; making a
/// document reads the routes and never runs an action, so it needs no database. Fails when the kept copy differs, as it
/// does after any change to the API or the version; ABP_CLUSTER_UPDATE_OPENAPI=1 writes it instead.
/// </summary>
public sealed class OpenApiDocumentTests
{
    [Fact]
    public async Task The_kept_backups_document_is_the_one_the_API_serves()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await builder.AddApplicationAsync<BackupsDocumentHost>();
        await using WebApplication app = builder.Build();
        await app.InitializeApplicationAsync();
        await app.StartAsync();

        JsonNode document = JsonNode.Parse(await app.GetTestClient().GetStringAsync($"/openapi/{BackupsDocumentHost.Name}.json"))!;
        string[] paths = [.. document["paths"]!.AsObject().Select(p => p.Key)];
        Assert.Equal(["/api/backups", "/api/backups/runs", "/api/backups/runs/{id}", "/api/backups/runs/{id}/downloads", "/api/backups/downloads/{token}"], paths);
        Assert.Equal(BackupsDocumentHost.Version, (string?)document["info"]!["version"]);

        string text = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";
        string kept = Path.Combine(RepositoryRoot(), "docs", "openapi", $"{BackupsDocumentHost.Name}.json");
        if (Environment.GetEnvironmentVariable("ABP_CLUSTER_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            await File.WriteAllTextAsync(kept, text);
            return;
        }

        Assert.True(File.Exists(kept), $"docs/openapi/{BackupsDocumentHost.Name}.json is missing: run the tests with ABP_CLUSTER_UPDATE_OPENAPI=1.");
        Assert.True((await File.ReadAllTextAsync(kept)).Replace("\r\n", "\n") == text,
            $"docs/openapi/{BackupsDocumentHost.Name}.json differs from the API: run the tests with ABP_CLUSTER_UPDATE_OPENAPI=1 and commit the change, "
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

/// <summary>The backups' HttpApi module and nothing else, its actions as their own document, with no servers and no worker.</summary>
[DependsOn(typeof(AbpClusterBackupsHttpApiModule))]
public sealed class BackupsDocumentHost : AbpModule
{
    public const string Name = "abpbackups";

    /// <summary>The packages' version (VersionPrefix), as the document names it.</summary>
    public static string Version => typeof(AbpClusterBackupsModule).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public override void PreConfigureServices(ServiceConfigurationContext context) => PreConfigure<BackupsOptions>(o => o.RunWorker = false);

    public override void ConfigureServices(ServiceConfigurationContext context) =>
        context.Services.AddOpenApi(Name, options =>
        {
            Assembly assembly = typeof(AbpClusterBackupsHttpApiModule).Assembly;
            options.ShouldInclude = d => d.ActionDescriptor is ControllerActionDescriptor action && action.ControllerTypeInfo.Assembly == assembly;
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Servers?.Clear(); // the kept copy doesn't depend on where it was made
                document.Info.Title = "AbpCluster.Backups API";
                document.Info.Version = Version;
                document.Info.Description = "AbpCluster.Backups.HttpApi's actions under api/backups (a host may serve them under its own prefix): the schedule "
                    + "and the places the server names, the latest runs, one now, and a download link that works once where the server allows it. "
                    + "Errors are ABP's: { \"error\": { \"code\", \"message\", \"details\", \"data\", \"validationErrors\" } }; a used or expired link "
                    + "answers 410 with code backup_link_gone.";
                return Task.CompletedTask;
            });
        });

    public override void OnApplicationInitialization(ApplicationInitializationContext context)
    {
        IApplicationBuilder app = context.GetApplicationBuilder();
        app.UseRouting();
        app.UseConfiguredEndpoints(endpoints => endpoints.MapOpenApi());
    }
}
