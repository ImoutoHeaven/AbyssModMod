using AbyssMod;
using Xunit;

namespace AbyssMod.Tests;

public class UpstreamTranslationPolicyTests
{
    [Fact]
    public void Resolve_ignores_legacy_cdn_and_language_values()
    {
        var resolved = UpstreamTranslationPolicy.Resolve(
            "https://raw.githubusercontent.com/s88037zz/dotabyss-translation/main/translations",
            "zh_Hant"
        );

        Assert.Equal(
            "https://raw.githubusercontent.com/anosu/dotabyss-translation/refs/heads/main/translations",
            resolved.Cdn
        );
        Assert.Equal("zh_Hans", resolved.Language);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Resolve_preserves_empty_cdn_when_remote_repository_is_disabled(string? cdn)
    {
        var resolved = UpstreamTranslationPolicy.Resolve(cdn!, "zh_Hant");

        Assert.Equal(string.Empty, resolved.Cdn);
        Assert.Equal("zh_Hans", resolved.Language);
    }

    [Fact]
    public void Resolve_preserves_custom_mirror_cdn_and_trims_trailing_slash()
    {
        var resolved = UpstreamTranslationPolicy.Resolve(
            " https://mirror.example.com/dotabyss/translations/ ",
            "zh_Hans"
        );

        Assert.Equal("https://mirror.example.com/dotabyss/translations", resolved.Cdn);
        Assert.Equal("zh_Hans", resolved.Language);
    }
}
