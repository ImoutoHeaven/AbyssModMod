#nullable enable

using System;
using System.IO;
using AbyssMod.Services;
using Xunit;

namespace AbyssMod.Tests;

public class UpstreamTranslationProtocolTests
{
    [Fact]
    public void NormalizeLanguageTag_converts_underscore_to_bcp47_hyphen()
    {
        Assert.Equal("zh-Hans", TranslationPaths.NormalizeLanguageTag("zh_Hans"));
        Assert.Equal("zh-Hans", TranslationPaths.NormalizeLanguageTag(" zh_Hans "));
        Assert.Equal("zh-Hans", TranslationPaths.NormalizeLanguageTag(null));
        Assert.Equal("en-US", TranslationPaths.NormalizeLanguageTag("en_US"));
    }

    [Fact]
    public void NormalizeHttpBaseUrl_validates_scheme_and_falls_back_on_invalid()
    {
        Assert.Equal(
            "https://translation.ntr.best/dotabyss",
            TranslationPaths.NormalizeHttpBaseUrl(
                " https://translation.ntr.best/dotabyss/ ",
                TranslationPaths.DefaultDictionaryCdn,
                out bool usedFallback1
            )
        );
        Assert.False(usedFallback1);

        Assert.Equal(
            "http://127.0.0.1:8080/dict",
            TranslationPaths.NormalizeHttpBaseUrl(
                "http://127.0.0.1:8080/dict///",
                TranslationPaths.DefaultDictionaryCdn,
                out bool usedFallback2
            )
        );
        Assert.False(usedFallback2);

        Assert.Equal(
            TranslationPaths.DefaultManifestRootUrl,
            TranslationPaths.NormalizeHttpBaseUrl(
                "ftp://invalid.example.com",
                TranslationPaths.DefaultManifestRootUrl,
                out bool usedFallback3
            )
        );
        Assert.True(usedFallback3);

        Assert.Equal(
            TranslationPaths.DefaultDictionaryCdn,
            TranslationPaths.NormalizeHttpBaseUrl(
                "   ",
                TranslationPaths.DefaultDictionaryCdn,
                out bool usedFallback4
            )
        );
        Assert.True(usedFallback4);
    }

    [Fact]
    public void BuildUrls_and_cache_paths_use_upstream_yaku_ntr_layout()
    {
        Assert.Equal(
            "https://yaku.ntr.best/api/projects/dotabyss/manifest/zh-Hans",
            TranslationPaths.BuildManifestUrl(TranslationPaths.DefaultManifestRootUrl, "zh_Hans")
        );
        Assert.Equal(
            "https://translation.ntr.best/dotabyss/zh-Hans/static.json",
            TranslationPaths.BuildDictionaryUrl(
                TranslationPaths.DefaultDictionaryCdn,
                "zh_Hans",
                TranslationPaths.Static
            )
        );
        Assert.Equal(
            "https://translation.ntr.best/dotabyss/zh-Hans/novels/mas_1001000101.json",
            TranslationPaths.BuildDictionaryUrl(
                TranslationPaths.DefaultDictionaryCdn,
                "zh_Hans",
                "novels/mas_1001000101"
            )
        );

        const string cacheRoot = "cache/translations";
        Assert.Equal(
            Path.Combine(cacheRoot, "zh-Hans", "static.json"),
            TranslationPaths.BuildResourceCachePath(cacheRoot, "zh_Hans", "static")
        );
        Assert.Equal(
            Path.Combine(cacheRoot, "zh-Hans", "novels", "mas_1001000101.json"),
            TranslationPaths.BuildResourceCachePath(cacheRoot, "zh_Hans", "novels/mas_1001000101")
        );
        Assert.Equal(
            Path.Combine(cacheRoot, "zh-Hans", "manifest.index.json"),
            TranslationPaths.BuildManifestIndexPath(cacheRoot, "zh_Hans")
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../secret")]
    [InlineData("novels/../secret")]
    [InlineData("/leading")]
    [InlineData("trailing/")]
    [InlineData("bad\\slash")]
    [InlineData("novels//empty")]
    public void ValidateResourceKey_rejects_traversal_and_malformed_keys(string key)
    {
        Assert.Throws<ArgumentException>(() => TranslationPaths.ValidateResourceKey(key));
    }
}
