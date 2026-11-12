using System;

namespace AbyssMod;

public static class UpstreamTranslationPolicy
{
    public const string Cdn = "https://raw.githubusercontent.com/anosu/dotabyss-translation/refs/heads/main/translations";
    public const string Language = "zh_Hans";
    private const string LegacyCdnMarker = "s88037zz/dotabyss-translation";

    public static (string Cdn, string Language) Resolve(string cdn, string language)
    {
        if (string.IsNullOrWhiteSpace(cdn))
            return (string.Empty, Language);

        string normalizedCdn = cdn.Trim().TrimEnd('/');
        if (normalizedCdn.Contains(LegacyCdnMarker, StringComparison.OrdinalIgnoreCase))
            return (Cdn, Language);

        return (normalizedCdn, Language);
    }
}
