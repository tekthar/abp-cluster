using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Volo.Abp.AspNetCore.ExceptionHandling;
using Volo.Abp.AspNetCore.Mvc;
using Volo.Abp.Modularity;

namespace AbpCluster.Backups.HttpApi;

/// <summary>
/// AbpCluster.Backups' admin API over HTTP: <c>[DependsOn(typeof(AbpClusterBackupsHttpApiModule))]</c> in the host's
/// module, and <see cref="BackupsHttpOptions"/> for the routes' prefix, the policy and what the sensitive actions need.
/// </summary>
[DependsOn(typeof(AbpClusterBackupsModule), typeof(AbpAspNetCoreMvcModule))]
public class AbpClusterBackupsHttpApiModule : AbpModule
{
    public override void PreConfigureServices(ServiceConfigurationContext context) =>
        PreConfigure<IMvcBuilder>(mvc => mvc.AddApplicationPartIfNotExists(typeof(AbpClusterBackupsHttpApiModule).Assembly));

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.TryAddTransient<IBackupRights, PolicyBackupRights>();
        context.Services.AddTransient<IConfigureOptions<MvcOptions>, BackupsHttpMvcSetup>();
        // The codes as the API means them; ABP answers a refusal it doesn't know with 403.
        Configure<AbpExceptionHttpStatusCodeOptions>(o =>
        {
            o.Map(BackupErrorCodes.Forbidden, HttpStatusCode.Forbidden);
            o.Map(BackupErrorCodes.NotFound, HttpStatusCode.NotFound);
        });
    }
}

/// <summary>Puts <see cref="BackupsHttpConvention"/> into MVC once the host's <see cref="BackupsHttpOptions"/> are known.</summary>
internal sealed class BackupsHttpMvcSetup(IOptions<BackupsHttpOptions> options) : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions mvc) => mvc.Conventions.Add(new BackupsHttpConvention(options.Value));
}

/// <summary>
/// The package's controller under the host's prefix, behind its policy (or a signed-in caller), visible to the API
/// explorer in the host's group, with the host's additions on the sensitive actions and on every action.
/// </summary>
internal sealed class BackupsHttpConvention(BackupsHttpOptions options) : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        AttributeRouteModel prefix = new(new RouteAttribute(options.RoutePrefix.Trim('/')));
        AuthorizationPolicy signedIn = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        foreach (ControllerModel controller in application.Controllers.Where(c => c.ControllerType.Assembly == typeof(BackupsHttpConvention).Assembly))
        {
            foreach (SelectorModel selector in controller.Selectors)
            {
                selector.AttributeRouteModel = AttributeRouteModel.CombineAttributeRouteModel(prefix, selector.AttributeRouteModel);
            }

            controller.Filters.Add(options.Policy is { Length: > 0 } policy ? new AuthorizeFilter(policy) : new AuthorizeFilter(signedIn));
            controller.ApiExplorer.IsVisible = true;
            controller.ApiExplorer.GroupName = options.OpenApiGroupName;
            foreach (ActionModel action in controller.Actions)
            {
                if (action.Attributes.OfType<BackupSensitiveAttribute>().Any())
                {
                    options.Sensitive?.Invoke(action);
                }

                options.Configure?.Invoke(action);
            }
        }
    }
}
