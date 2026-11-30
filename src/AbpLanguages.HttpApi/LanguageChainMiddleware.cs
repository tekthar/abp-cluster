using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AbpLanguages.HttpApi;

/// <summary>The request's language chain, from what the person asked for.</summary>
public static class LanguageChainApplicationBuilderExtensions
{
    /// <summary>
    /// Sets <see cref="LanguageChain.Current"/> for each request (or each under <paramref name="pathPrefix"/>, such as
    /// <c>/api</c>) from its <c>Accept-Language</c>, matched to the site's enabled languages, with the
    /// <see cref="LanguagesHttpOptions.PreferenceCookie"/> first for a browser's request when the host names one. Put it
    /// before what answers in a person's language. The languages are read as <see cref="LanguagesCache"/> keeps them, so
    /// this costs no database round trip on most requests.
    /// </summary>
    public static IApplicationBuilder UseLanguageChain(this IApplicationBuilder app, PathString pathPrefix = default) =>
        app.Use(async (http, next) =>
        {
            if (!pathPrefix.HasValue || http.Request.Path.StartsWithSegments(pathPrefix))
            {
                LanguagesCache languages = http.RequestServices.GetRequiredService<LanguagesCache>();
                await languages.SnapshotAsync(http.RequestAborted);
                LanguageChain.Current = languages.ChainFor(Asked(http, http.RequestServices.GetRequiredService<IOptions<LanguagesHttpOptions>>().Value.PreferenceCookie));
            }

            await next(http);
        });

    /// <summary>What the request asks for: the chosen language's cookie (a browser's request only), then its header.</summary>
    internal static string Asked(HttpContext http, string? preferenceCookie)
    {
        string accept = http.Request.Headers.AcceptLanguage.ToString();
        return preferenceCookie is { Length: > 0 } && http.Request.Headers.Authorization.Count == 0
            && http.Request.Cookies[preferenceCookie] is { Length: > 0 } chosen
            ? accept.Length > 0 ? $"{chosen}, {accept}" : chosen
            : accept;
    }
}
