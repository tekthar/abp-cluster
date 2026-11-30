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

namespace AbpWebhooks.HttpApi;

/// <summary>
/// The webhooks' admin API over HTTP (0.9.0): <c>[DependsOn(typeof(AbpWebhooksHttpApiModule))]</c> in the host's module,
/// <c>AddWebhookDefinitions</c> for the webhooks themselves, and <see cref="WebhooksHttpOptions"/> for the prefixes and the
/// policy. The host gives <see cref="IWebhookRights"/> for a scope's and <see cref="IWebhookStepUp"/> for what a change
/// of where data goes needs.
/// </summary>
[DependsOn(typeof(AbpWebhooksModule), typeof(AbpAspNetCoreMvcModule))]
public class AbpWebhooksHttpApiModule : AbpModule
{
    public override void PreConfigureServices(ServiceConfigurationContext context) =>
        PreConfigure<IMvcBuilder>(mvc => mvc.AddApplicationPartIfNotExists(typeof(AbpWebhooksHttpApiModule).Assembly));

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.TryAddTransient<IWebhookRights, PolicyWebhookRights>();
        context.Services.TryAddTransient<IWebhookStepUp, NoWebhookStepUp>();
        context.Services.AddTransient<IConfigureOptions<MvcOptions>, WebhooksHttpMvcSetup>();
        // The codes as the API means them; ABP would answer each with 403.
        Configure<AbpExceptionHttpStatusCodeOptions>(o =>
        {
            o.Map(WebhookErrorCodes.Forbidden, HttpStatusCode.Forbidden);
            o.Map(WebhookErrorCodes.Invalid, HttpStatusCode.BadRequest);
        });
    }
}

/// <summary>Puts <see cref="WebhooksHttpConvention"/> into MVC once the host's <see cref="WebhooksHttpOptions"/> are known.</summary>
internal sealed class WebhooksHttpMvcSetup(IOptions<WebhooksHttpOptions> options) : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions mvc) => mvc.Conventions.Add(new WebhooksHttpConvention(options.Value));
}

/// <summary>
/// The site's controller under its prefix and behind the host's policy (or a signed-in caller), a scope's under its own
/// behind a signed-in caller (the host's rights decide), both visible to the API explorer in the host's group.
/// </summary>
internal sealed class WebhooksHttpConvention(WebhooksHttpOptions options) : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        AuthorizationPolicy signedIn = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        foreach (ControllerModel controller in application.Controllers.Where(c => c.ControllerType.Assembly == typeof(WebhooksHttpConvention).Assembly))
        {
            bool site = controller.ControllerType.AsType() == typeof(SiteWebhooksController);
            AttributeRouteModel prefix = new(new RouteAttribute((site ? options.RoutePrefix : options.ScopeRoutePrefix).Trim('/')));
            foreach (SelectorModel selector in controller.Selectors)
            {
                selector.AttributeRouteModel = AttributeRouteModel.CombineAttributeRouteModel(prefix, selector.AttributeRouteModel);
            }

            controller.Filters.Add(site && options.Policy is { Length: > 0 } policy ? new AuthorizeFilter(policy) : new AuthorizeFilter(signedIn));
            controller.ApiExplorer.IsVisible = true;
            controller.ApiExplorer.GroupName = options.OpenApiGroupName;
            foreach (ActionModel action in controller.Actions)
            {
                options.Configure?.Invoke(action);
            }
        }
    }
}
