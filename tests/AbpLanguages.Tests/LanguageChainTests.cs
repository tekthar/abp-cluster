using AbpLanguages.HttpApi;
using Microsoft.AspNetCore.Http;

namespace AbpLanguages.Tests;

/// <summary>A name written once with renditions, the request's chain, and what a request asks for: no database.</summary>
public sealed class LanguageChainTests
{
    private static readonly Dictionary<string, string> Omar = new() { ["ar"] = "عمر السبيعي" };

    [Fact]
    public void A_written_name_shows_its_rendition_only_to_a_reader_of_that_language()
    {
        Assert.Equal("عمر السبيعي", new LanguageChain(["ar"]).PickWritten("Omar Alsubaie", Omar));
        Assert.Equal("عمر السبيعي", new LanguageChain(["AR"]).PickWritten("Omar Alsubaie", Omar));
        Assert.Equal("Omar Alsubaie", new LanguageChain(["en"]).PickWritten("Omar Alsubaie", Omar));
        // A French reader gets the written name, never the Arabic rendition in its place: the source language comes first.
        Assert.Equal("Omar Alsubaie", new LanguageChain(["fr"]).PickWritten("Omar Alsubaie", Omar));
        Assert.Equal("Omar Alsubaie", new LanguageChain(["ar"]).PickWritten("Omar Alsubaie", null));
        Assert.Equal("Omar Alsubaie", new LanguageChain(["ar"]).PickWritten("Omar Alsubaie", new Dictionary<string, string> { ["ar"] = " " }));
        // A chain whose source isn't English: its source language is the written name.
        Assert.Equal("Omar", new LanguageChain(["de"], source: "fr").PickWritten("Omar", new Dictionary<string, string> { ["en"] = "Omar (en)" }));
        Assert.Equal("fr", new LanguageChain(["de"], source: "fr").Source);
        Assert.Equal("ar > en", new LanguageChain(["ar"]).ToString());
    }

    [Fact]
    public async Task The_current_chain_is_the_requests_and_the_source_alone_outside_one()
    {
        Assert.Equal(["en"], LanguageChain.Current.Codes);
        LanguageChain? seen = null;
        await Task.Run(() =>
        {
            LanguageChain.Current = new LanguageChain(["ar"]);
            seen = LanguageChain.Current;
        });
        Assert.Equal(["ar", "en"], seen!.Codes);
        Assert.Equal(["en"], LanguageChain.Current.Codes);
    }

    [Fact]
    public void A_browsers_chosen_language_comes_before_its_header_and_a_tokens_request_keeps_its_header()
    {
        static HttpContext Request(string? accept, string? cookie, bool bearer)
        {
            DefaultHttpContext http = new();
            if (accept is not null)
            {
                http.Request.Headers.AcceptLanguage = accept;
            }

            if (cookie is not null)
            {
                http.Request.Headers.Cookie = $"NEXT_LOCALE={cookie}";
            }

            if (bearer)
            {
                http.Request.Headers.Authorization = "Bearer x";
            }

            return http;
        }

        Assert.Equal("ar, en-US", LanguageChainApplicationBuilderExtensions.Asked(Request("en-US", "ar", bearer: false), "NEXT_LOCALE"));
        Assert.Equal("ar", LanguageChainApplicationBuilderExtensions.Asked(Request(null, "ar", bearer: false), "NEXT_LOCALE"));
        Assert.Equal("en-US", LanguageChainApplicationBuilderExtensions.Asked(Request("en-US", "ar", bearer: true), "NEXT_LOCALE"));
        Assert.Equal("en-US", LanguageChainApplicationBuilderExtensions.Asked(Request("en-US", "ar", bearer: false), null));
    }
}
