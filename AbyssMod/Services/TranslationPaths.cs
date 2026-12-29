#nullable enable

using System;
using System.IO;

namespace AbyssMod.Services;

/// <summary>
/// 翻译资源路径与 URL 规范化工具（Tier 1 纯 BCL）。
/// </summary>
public static class TranslationPaths
{
    public const string DefaultDictionaryCdn = "https://translation.ntr.best/dotabyss";
    public const string DefaultManifestRootUrl = "https://yaku.ntr.best/api/projects/dotabyss/manifest";
    public const string DefaultLanguage = "zh_Hans";
    public const string ManifestIndexFileName = "manifest.index.json";

    public const string Names = "names";
    public const string UiTexts = "ui_texts";
    public const string Static = "static";
    public const string Novels = "novels";
    public const string Other = "other";
    public const string AbilityDescriptions = "ability_descriptions";

    public static string NormalizeLanguageTag(string? language)
    {
        string trimmed = (language ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            trimmed = DefaultLanguage;
        return trimmed.Replace('_', '-');
    }

    public static string NormalizeHttpBaseUrl(
        string? rawUrl,
        string fallbackUrl,
        out bool usedFallback
    )
    {
        string candidate = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
        if (
            candidate.Length > 0
            && Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            usedFallback = false;
            return candidate;
        }

        usedFallback = true;
        return (fallbackUrl ?? string.Empty).Trim().TrimEnd('/');
    }

    public static string BuildManifestUrl(string manifestRootUrl, string? language)
    {
        string root = (manifestRootUrl ?? string.Empty).Trim().TrimEnd('/');
        return $"{root}/{NormalizeLanguageTag(language)}";
    }

    public static string BuildDictionaryUrl(
        string dictionaryCdn,
        string? language,
        string resourceKey
    )
    {
        string normalizedKey = ValidateResourceKey(resourceKey);
        string root = (dictionaryCdn ?? string.Empty).Trim().TrimEnd('/');
        return $"{root}/{NormalizeLanguageTag(language)}/{normalizedKey}.json";
    }

    public static string BuildStaticCacheDirectory(string cacheRoot, string? language) =>
        Path.Combine(cacheRoot, NormalizeLanguageTag(language));

    public static string BuildManifestIndexPath(string cacheRoot, string? language) =>
        Path.Combine(BuildStaticCacheDirectory(cacheRoot, language), ManifestIndexFileName);

    public static string BuildResourceCachePath(
        string cacheRoot,
        string? language,
        string resourceKey
    )
    {
        string normalizedKey = ValidateResourceKey(resourceKey);
        string baseDir = BuildStaticCacheDirectory(cacheRoot, language);
        string[] segments = normalizedKey.Split('/');
        string combined = baseDir;
        foreach (string segment in segments)
            combined = Path.Combine(combined, segment);
        return combined + ".json";
    }

    public static string ValidateResourceKey(string? resourceKey)
    {
        if (string.IsNullOrWhiteSpace(resourceKey))
            throw new ArgumentException("Resource key must not be empty.", nameof(resourceKey));

        string key = resourceKey.Trim();
        if (key.StartsWith('/') || key.EndsWith('/') || key.Contains('\\'))
            throw new ArgumentException($"Invalid resource key: {resourceKey}", nameof(resourceKey));

        string[] segments = key.Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
                throw new ArgumentException(
                    $"Invalid resource key segment in: {resourceKey}",
                    nameof(resourceKey)
                );
        }

        return key;
    }
}
