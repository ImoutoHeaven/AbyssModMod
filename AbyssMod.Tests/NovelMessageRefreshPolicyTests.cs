using AbyssMod.Patches;
using Xunit;

namespace AbyssMod.Tests;

public class NovelMessageRefreshPolicyTests
{
    [Fact]
    public void Refresh_waits_until_the_current_message_has_finished_typing()
    {
        Assert.False(NovelMessageRefreshPolicy.ShouldRefresh(
            typewriterFinished: false,
            source: "わわわわ～～～っ！",
            displayed: "わわわわ～～～っ！",
            translated: "哇哇哇哇～～～！"));
    }

    [Fact]
    public void Refreshes_an_unmodified_completed_message_once_translation_is_available()
    {
        Assert.True(NovelMessageRefreshPolicy.ShouldRefresh(
            typewriterFinished: true,
            source: "わわわわ～～～っ！",
            displayed: "わわわわ～～～っ！",
            translated: "哇哇哇哇～～～！"));
    }

    [Fact]
    public void Does_not_refresh_when_displayed_translation_is_unchanged_but_upgrades_when_script_overrides_sentence()
    {
        Assert.False(NovelMessageRefreshPolicy.ShouldRefresh(
            typewriterFinished: true,
            source: "ファリスの声だ",
            displayed: "是法里斯的声音",
            translated: "是法里斯的声音"));

        Assert.True(NovelMessageRefreshPolicy.ShouldRefresh(
            typewriterFinished: true,
            source: "ファリスの声だ",
            displayed: "是法里斯的声音",
            translated: "是法莉丝的声音"));
    }

    [Fact]
    public void Does_not_track_a_parse_from_another_novel_text_component()
    {
        Assert.False(NovelMessageRefreshPolicy.ShouldTrackRefreshCandidate(
            translationEnabled: true,
            belongsToCurrentMessage: false,
            source: "わわわわ～～～っ！",
            displayed: "わわわわ～～～っ！"));
    }

    [Fact]
    public void Does_not_track_or_refresh_when_translation_is_disabled()
    {
        Assert.False(NovelMessageRefreshPolicy.ShouldTrackRefreshCandidate(
            translationEnabled: false,
            belongsToCurrentMessage: true,
            source: "わわわわ～～～っ！",
            displayed: "わわわわ～～～っ！"));

        Assert.False(NovelMessageRefreshPolicy.ShouldRefresh(
            translationEnabled: false,
            typewriterFinished: true,
            source: "わわわわ～～～っ！",
            displayed: "わわわわ～～～っ！",
            translated: "哇哇哇哇～～～！"));
    }

    [Fact]
    public void Processes_a_main_window_message_once_when_translation_is_enabled()
    {
        Assert.True(NovelMessageRefreshPolicy.ShouldProcessMessageWindow(
            translationEnabled: true,
            isRefreshReplay: false,
            message: "わわわわ～～～っ！"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Does_not_process_disabled_or_refresh_replayed_window_messages(
        bool translationEnabled,
        bool isRefreshReplay
    )
    {
        Assert.False(NovelMessageRefreshPolicy.ShouldProcessMessageWindow(
            translationEnabled,
            isRefreshReplay,
            "わわわわ～～～っ！"));
    }

    [Fact]
    public void Processes_a_complete_novel_text_when_translation_is_enabled()
    {
        Assert.True(NovelMessageRefreshPolicy.ShouldProcessNovelText(
            translationEnabled: true,
            isRefreshReplay: false,
            message: "わわわわ～～～っ！"));
    }

    [Fact]
    public void Tracks_untranslated_and_fallback_translated_messages_from_the_current_window()
    {
        Assert.True(NovelMessageRefreshPolicy.ShouldTrackRefreshCandidate(
            translationEnabled: true,
            belongsToCurrentMessage: true,
            source: "わわわわ～～～っ！",
            displayed: "わわわわ～～～っ！"));

        Assert.True(NovelMessageRefreshPolicy.ShouldTrackRefreshCandidate(
            translationEnabled: true,
            belongsToCurrentMessage: true,
            source: "ファリスの声だ",
            displayed: "是法里斯的声音"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Captures_disabled_novel_text_but_ignores_refresh_replays(
        bool translationEnabled,
        bool isRefreshReplay
    )
    {
        Assert.Equal(!isRefreshReplay, NovelMessageRefreshPolicy.ShouldProcessNovelText(
            translationEnabled,
            isRefreshReplay,
            "わわわわ～～～っ！"));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void Resets_current_state_only_for_a_new_main_window_parse(
        bool belongsToCurrentMessage,
        bool isRefreshReplay,
        bool expected
    )
    {
        Assert.Equal(expected, NovelMessageRefreshPolicy.ShouldResetCurrentMessage(
            belongsToCurrentMessage,
            isRefreshReplay
        ));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("静态译文", true)]
    public void Uses_only_nonempty_static_translations_as_authoritative(
        string? translated,
        bool expected
    )
    {
        Assert.Equal(expected, NovelMessageRefreshPolicy.HasAuthoritativeTranslation(translated));
    }

    [Fact]
    public void Overlay_tracker_clears_stale_kana_entry_when_replaced_by_non_kana_message()
    {
        var tracker = new NovelOverlayTracker<string>(System.StringComparer.Ordinal);
        tracker.Record("center", source: "待って……", displayed: "待って……", trackForRefresh: true);
        Assert.True(tracker.TryGetSource("center", out string tracked));
        Assert.Equal("待って……", tracked);

        // Next message on the same overlay has no kana ("……"); prior entry must be cleared
        // so a late translation of "待って……" cannot overwrite "……".
        tracker.Record("center", source: "……", displayed: "……", trackForRefresh: false);
        Assert.False(tracker.TryGetSource("center", out _));
        Assert.False(tracker.TryRefresh(
            "center",
            translationEnabled: true,
            readyToDisplay: true,
            translated: "等等……",
            out _
        ));
    }

    [Fact]
    public void Overlay_tracker_preserves_distinct_choice_sources_when_initial_translations_collide()
    {
        var choices = new NovelOverlayTracker<int>();
        choices.Record(0, source: "はい", displayed: "是", trackForRefresh: true);
        choices.Record(1, source: "ええ", displayed: "是", trackForRefresh: true);

        Assert.True(choices.TryGetSource(0, out string source0));
        Assert.True(choices.TryGetSource(1, out string source1));
        Assert.Equal("はい", source0);
        Assert.Equal("ええ", source1);

        // Identical Sentence translation does not trigger redundant replay.
        Assert.False(choices.TryRefresh(0, true, true, "是", out _));
        Assert.False(choices.TryRefresh(1, true, true, "是", out _));

        // Distinct Script translations upgrade each choice slot independently without collision.
        Assert.True(choices.TryRefresh(0, true, true, "好的", out string updated0));
        Assert.True(choices.TryRefresh(1, true, true, "嗯", out string updated1));
        Assert.Equal("好的", updated0);
        Assert.Equal("嗯", updated1);
    }
}
