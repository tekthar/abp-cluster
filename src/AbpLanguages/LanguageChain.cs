namespace AbpLanguages;

/// <summary>
/// The languages to try, in order, when showing something translated: the language asked for, its fallbacks, the
/// site's default, and last the source language every text is written in first. A name kept by language
/// (<c>{ "en": "Open", "ar": "مفتوح" }</c>) is chosen with <see cref="Pick"/>; a name written once with renditions
/// (a person's) with <see cref="PickWritten"/>. <see cref="Current"/> is the request's, which the host sets
/// (<c>UseLanguageChain</c> in AbpLanguages.HttpApi does it from <c>Accept-Language</c>).
/// </summary>
public sealed class LanguageChain
{
    private static readonly AsyncLocal<LanguageChain?> Ambient = new();

    public LanguageChain(IEnumerable<string> codes, string source = AbpLanguagesOptions.DefaultSource)
    {
        Source = source;
        List<string> list = [];
        foreach (string code in codes.Append(source))
        {
            if (!string.IsNullOrWhiteSpace(code) && !list.Contains(code, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(code);
            }
        }

        Codes = list;
    }

    /// <summary>The source language alone: for what's stored, which must not depend on who is asking.</summary>
    public static LanguageChain Invariant(string source = AbpLanguagesOptions.DefaultSource) => new([], source);

    /// <summary>
    /// The chain of the request being answered, which the host sets for each request; the source language alone outside
    /// one (jobs, workers). For what a person reads in the answer, never for what's stored.
    /// </summary>
    public static LanguageChain Current
    {
        get => Ambient.Value ?? Invariant();
        set => Ambient.Value = value;
    }

    /// <summary>The source language, which the chain always ends with: built-in texts and names are written in it first.</summary>
    public string Source { get; }

    /// <summary>The languages in order; always ends with the source language.</summary>
    public IReadOnlyList<string> Codes { get; }

    /// <summary>The language asked for (the chain's first).</summary>
    public string Language => Codes[0];

    /// <summary>
    /// The first non-empty name in the chain's order, else any name at all, else <paramref name="fallback"/> (usually
    /// the key), so something readable always shows.
    /// </summary>
    public string Pick(IReadOnlyDictionary<string, string>? names, string fallback)
    {
        if (names is null || names.Count == 0)
        {
            return fallback;
        }

        foreach (string code in Codes)
        {
            foreach ((string language, string name) in names)
            {
                if (string.Equals(language, code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
        }

        return names.Values.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? fallback;
    }

    /// <summary>
    /// A name written once (<paramref name="written"/>, which stands for the source language) with renditions in other
    /// languages, as a person's name is: the chain's first language that has a rendition, the source language being the
    /// written name. Never another language's rendition in its place, so a reader of the source language never gets a
    /// rendition someone added only for another language's readers.
    /// </summary>
    public string PickWritten(string written, IReadOnlyDictionary<string, string>? names)
    {
        if (names is null || names.Count == 0)
        {
            return written;
        }

        foreach (string code in Codes)
        {
            foreach ((string language, string name) in names)
            {
                if (string.Equals(language, code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }

            if (string.Equals(code, Source, StringComparison.OrdinalIgnoreCase))
            {
                return written;
            }
        }

        return written;
    }

    public override string ToString() => string.Join(" > ", Codes);
}
