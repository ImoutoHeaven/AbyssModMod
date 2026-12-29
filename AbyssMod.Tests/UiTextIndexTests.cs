using AbyssMod.Services;
using Xunit;

namespace AbyssMod.Tests;

public class UiTextIndexTests
{
    [Fact]
    public void Empty_index_has_zero_count_and_returns_false()
    {
        Assert.Equal(0, UiTextIndex.Empty.Count);
        Assert.False(UiTextIndex.Empty.HasEntries);
        Assert.False(UiTextIndex.Empty.TryTranslate("Canvas/Title", "開始", out _));
    }

    [Fact]
    public void Exact_path_match_succeeds()
    {
        var index = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/Header/Title"] = new() { ["編成"] = "编队" },
            }
        );

        Assert.True(index.HasEntries);
        Assert.Equal(1, index.Count);
        Assert.True(index.TryTranslate("Canvas/Header/Title", "編成", out string translated));
        Assert.Equal("编队", translated);
    }

    [Fact]
    public void Wildcard_path_matches_single_and_multi_segments_and_respects_segment_count()
    {
        var index = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/List/*/Name"] = new() { ["強化"] = "强化" },
                ["Canvas/*/*/Label"] = new() { ["決定"] = "确定" },
                ["Canvas/List/*/Sub/Name"] = new() { ["強化"] = "深层强化" },
            }
        );

        Assert.True(index.TryTranslate("Canvas/List/Item1/Name", "強化", out string t1));
        Assert.Equal("强化", t1);

        Assert.True(index.TryTranslate("Canvas/Panel/Row2/Label", "決定", out string t2));
        Assert.Equal("确定", t2);

        Assert.True(index.TryTranslate("Canvas/List/Item1/Sub/Name", "強化", out string t3));
        Assert.Equal("深层强化", t3);

        // Segment count mismatch must not hit the wildcard rule for ASCII token
        var asciiIndex = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/List/*/Lv"] = new() { ["Lv"] = "等级" },
            }
        );
        Assert.True(asciiIndex.TryTranslate("Canvas/List/Item1/Lv", "Lv", out string lv1));
        Assert.Equal("等级", lv1);
        Assert.False(asciiIndex.TryTranslate("Canvas/List/Item1/Extra/Lv", "Lv", out _));
    }

    [Fact]
    public void Placeholder_templates_support_single_multiple_and_repeated_backreference()
    {
        var index = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/Panel"] = new()
                {
                    ["残り{0}回"] = "剩余{0}次",
                    ["{0} / {1} 個所持"] = "持有 {0} / {1} 个",
                    ["同じ{0}と{0}"] = "相同的{0}与{0}",
                },
            }
        );

        Assert.True(index.TryTranslate("Canvas/Panel", "残り5回", out string single));
        Assert.Equal("剩余5次", single);

        Assert.True(index.TryTranslate("Canvas/Panel", "3 / 10 個所持", out string multi));
        Assert.Equal("持有 3 / 10 个", multi);

        Assert.True(index.TryTranslate("Canvas/Panel", "同じ火と火", out string backRefMatch));
        Assert.Equal("相同的火与火", backRefMatch);

        Assert.False(index.TryTranslate("Canvas/Panel", "同じ火と水", out _));
    }

    [Fact]
    public void Placeholder_templates_escape_regex_metacharacters()
    {
        var index = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/Stats"] = new()
                {
                    ["ATK +({0}) [{1}].$"] = "攻击力 +({0}) [{1}].$",
                },
            }
        );

        Assert.True(
            index.TryTranslate("Canvas/Stats", "ATK +(120) [SSR].$", out string translated)
        );
        Assert.Equal("攻击力 +(120) [SSR].$", translated);

        // Metacharacters must match literally, not as regex operators
        Assert.False(index.TryTranslate("Canvas/Stats", "ATK (120) SSR X$", out _));
    }

    [Fact]
    public void Pure_ascii_and_symbols_match_on_exact_path_only_and_never_globally()
    {
        var index = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/Card/Level"] = new()
                {
                    ["Lv"] = "等级",
                    ["Lv."] = "等级.",
                    ["×"] = "x",
                    ["100%"] = "百分之百",
                },
            }
        );

        Assert.True(index.TryTranslate("Canvas/Card/Level", "Lv", out string lv));
        Assert.Equal("等级", lv);
        Assert.True(index.TryTranslate("Canvas/Card/Level", "Lv.", out string lvDot));
        Assert.Equal("等级.", lvDot);
        Assert.True(index.TryTranslate("Canvas/Card/Level", "×", out string times));
        Assert.Equal("x", times);
        Assert.True(index.TryTranslate("Canvas/Card/Level", "100%", out string pct));
        Assert.Equal("百分之百", pct);

        Assert.False(index.TryTranslate("Canvas/Other/Path", "Lv", out _));
        Assert.False(index.TryTranslate("Canvas/Other/Path", "Lv.", out _));
        Assert.False(index.TryTranslate("Canvas/Other/Path", "×", out _));
        Assert.False(index.TryTranslate("Canvas/Other/Path", "100%", out _));
        Assert.False(index.TryTranslate(null, "Lv", out _));
    }

    [Fact]
    public void Unambiguous_cjk_literal_falls_back_globally_but_ambiguous_literal_is_excluded()
    {
        var index = new UiTextIndex(
            new Dictionary<string, Dictionary<string, string>>
            {
                ["Canvas/A"] = new()
                {
                    ["ショップ"] = "商店",
                    ["閉じる"] = "关闭",
                    ["獲得"] = "获得",
                    ["残り{0}秒"] = "剩余{0}秒",
                },
                ["Canvas/B"] = new()
                {
                    ["ショップ"] = "商店",
                    ["閉じる"] = "收起",
                },
            }
        );

        // Same translation across multiple paths -> unambiguous -> allowed globally
        Assert.True(index.TryTranslate("Canvas/Unknown/Path", "ショップ", out string shop));
        Assert.Equal("商店", shop);

        // Single-path CJK literal -> allowed globally
        Assert.True(index.TryTranslate("Canvas/Unknown/Path", "獲得", out string gain));
        Assert.Equal("获得", gain);

        // Conflicting translations across paths -> ambiguous -> excluded globally
        Assert.False(index.TryTranslate("Canvas/Unknown/Path", "閉じる", out _));
        Assert.True(index.TryTranslate("Canvas/A", "閉じる", out string closeA));
        Assert.Equal("关闭", closeA);
        Assert.True(index.TryTranslate("Canvas/B", "閉じる", out string closeB));
        Assert.Equal("收起", closeB);

        // Placeholder templates must NOT participate in global fallback
        Assert.False(index.TryTranslate("Canvas/Unknown/Path", "残り30秒", out _));
        Assert.True(index.TryTranslate("Canvas/A", "残り30秒", out string sec));
        Assert.Equal("剩余30秒", sec);
    }
}
