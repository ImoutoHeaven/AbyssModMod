using Xunit;

namespace AbyssMod.Tests;

public class TranslationLoadingPolicyTests
{
    [Fact]
    public void Static_resources_load_independently_of_the_display_toggle()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Services", "TranslationManager.cs")
        );
        var start = source.IndexOf("public async Task LoadTranslationAsync()", StringComparison.Ordinal);
        var end = source.IndexOf("private static Dictionary<string, string> BuildFallbackDictionary", start, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.DoesNotContain("Config.Translation.Value", method);
        Assert.Contains("finally", method);
        Assert.Contains("_staticLoadCompleted = true;", method);
    }

    [Fact]
    public void Current_novel_refresh_requests_loading_without_blocking_the_unity_thread()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf("private static void RefreshStaticMessage()", StringComparison.Ordinal);
        var end = source.IndexOf("private static void RefreshMachineTranslationMessage()", start, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("RequestCurrentNovelTranslation();", method);
        Assert.DoesNotContain(".Wait()", method);
        Assert.DoesNotContain("Plugin.Trans", source);

        var managerSource = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Services", "TranslationManager.cs")
        );
        Assert.Contains("Task.Run", managerSource);
        Assert.Contains("public static TranslationManager Current", managerSource);
    }

    [Fact]
    public void Enabled_novel_entry_waits_for_translation_before_rendering()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf("public static void SetupTranslation", StringComparison.Ordinal);
        var end = source.IndexOf("[HarmonyPostfix]", start + 1, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("EnsureNovelTranslationLoaded", method);
    }

    [Fact]
    public void Machine_translation_handle_checks_the_display_toggle_before_cache_lookup()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Services", "MachineTranslator.cs")
        );
        var start = source.IndexOf("public static string Handle", StringComparison.Ordinal);
        var cacheLookup = source.IndexOf("_cache.TryGetValue", start, StringComparison.Ordinal);
        var beforeCacheLookup = source.Substring(start, cacheLookup - start);

        Assert.Contains("Config.Translation.Value", beforeCacheLookup);
    }

    [Fact]
    public void Static_tables_are_published_only_after_a_complete_snapshot_is_built()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Services", "TranslationManager.cs")
        );
        var start = source.IndexOf("public async Task LoadTranslationAsync()", StringComparison.Ordinal);
        var end = source.IndexOf("private static Dictionary<string, string> BuildFallbackDictionary", start + 1, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("_snapshot = new TranslationSnapshot(", method);
        Assert.DoesNotContain("_tables[type] =", method);
        Assert.DoesNotContain("_fieldTables[type] =", method);
    }

    [Fact]
    public void A_resolved_current_message_fallback_cancels_the_old_machine_candidate()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf("private static void ResolveCurrentMessageFallback()", StringComparison.Ordinal);
        var end = source.IndexOf("private static void TrackMachineTranslationMessage", start, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("ClearMachineTranslationMessage();", method);
    }

    [Fact]
    public void Cached_machine_fallback_waits_for_the_current_typewriter_to_finish()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf("private static void ResolveCurrentMessageFallback()", StringComparison.Ordinal);
        var end = source.IndexOf("private static void TrackMachineTranslationMessage", start, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("_staticMessageWindow._isPlay", method);
        Assert.Contains("TrackMachineTranslationMessage", method);
    }

    [Fact]
    public void Repeated_tracking_of_the_same_machine_candidate_preserves_refresh_state()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf("private static void TrackMachineTranslationMessage", StringComparison.Ordinal);
        var end = source.IndexOf("private static void ClearStaticMessage", start, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("ReferenceEquals(_messageWindow, messageWindow)", method);
        Assert.Contains("string.Equals(_machineTranslationSource, source", method);
    }

    [Fact]
    public void Novel_letter_text_is_excluded_before_contextual_ui_lookup()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "GeneralTextPatch.cs")
        );
        var applyStart = source.IndexOf("private static void ApplyTranslation", StringComparison.Ordinal);
        var applyEnd = source.IndexOf("private static bool IsNovelLetterText", applyStart, StringComparison.Ordinal);
        var apply = source.Substring(applyStart, applyEnd - applyStart);
        var enableStart = source.IndexOf("private static void TranslateStaticUiText", StringComparison.Ordinal);
        var enableEnd = source.IndexOf("// ─", enableStart, StringComparison.Ordinal);
        var enable = source.Substring(enableStart, enableEnd - enableStart);
        var applyGuard = apply.IndexOf("IsNovelLetterText(instance)", StringComparison.Ordinal);
        var applyLookup = apply.IndexOf("UiTextTranslator.Translate(instance, s)", StringComparison.Ordinal);
        var enableGuard = enable.IndexOf("IsNovelLetterText(text)", StringComparison.Ordinal);
        var enableLookup = enable.IndexOf("UiTextTranslator.Translate(text, text.text)", StringComparison.Ordinal);

        Assert.True(applyGuard >= 0 && applyGuard < applyLookup);
        Assert.Contains("_inTranslation || IsNovelLetterText(instance)", apply);
        Assert.True(enableGuard >= 0 && enableGuard < enableLookup);
    }

    [Fact]
    public void GeneralTextPatch_does_not_hook_TMP_Text_SetText()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "GeneralTextPatch.cs")
        );

        Assert.DoesNotContain("[HarmonyPatch(typeof(TMP_Text), \"SetText\"", source);
        Assert.DoesNotContain("[HarmonyPatch(typeof(TMP_Text), nameof(TMP_Text.SetText)", source);
    }

    [Fact]
    public void Novel_scene_preload_uses_the_id_from_the_same_scenario_data()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf(
            "public static void PreloadScenarioMachineTranslations",
            StringComparison.Ordinal
        );
        var end = source.IndexOf("[HarmonyPostfix]", start, StringComparison.Ordinal);
        var method = source.Substring(start, end - start);

        Assert.Contains("typeof(ScenarioData)", source.Substring(start - 200, 200));
        Assert.Contains("__instance._scriptId", method);
        Assert.DoesNotContain("PatchManager.NovelId", method);
    }

    [Fact]
    public void Novel_titles_and_speaker_names_do_not_require_remote_novel_dictionary()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf(
            "public static void SetTitleAndDescription",
            StringComparison.Ordinal
        );
        var end = source.IndexOf("public static void SetText", start, StringComparison.Ordinal);
        var metadataSection = source.Substring(start, end - start);

        Assert.DoesNotContain("TryGetCurrentNovel", metadataSection);
    }

    [Fact]
    public void Novel_parse_tracks_refresh_candidate_before_expanding_user_placeholder()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "TranslationPatch.cs")
        );
        var start = source.IndexOf("public static void SetText", StringComparison.Ordinal);
        var end = source.IndexOf(
            "public static void ShowMachineTranslationImmediately",
            start,
            StringComparison.Ordinal
        );
        var setText = source.Substring(start, end - start);
        var trackIndex = setText.IndexOf(
            "NovelMessageRefreshPolicy.ShouldTrackRefreshCandidate",
            StringComparison.Ordinal
        );
        var expandIndex = setText.IndexOf(
            "NovelTextTranslation.ExpandUserPlaceholder(resolved",
            StringComparison.Ordinal
        );

        Assert.True(trackIndex >= 0 && trackIndex < expandIndex);
        Assert.Contains("displayed: resolved", setText);
    }

    [Fact]
    public void Periodic_ui_refresh_scans_only_active_text_objects()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "GeneralTextPatch.cs")
        );
        var start = source.IndexOf("public static void RefreshVisibleText()", StringComparison.Ordinal);
        var end = source.IndexOf("private static void ApplyTranslation", start, StringComparison.Ordinal);
        var refresh = source.Substring(start, end - start);

        Assert.Contains("FindObjectsOfType<TMP_Text>(false)", refresh);
        Assert.DoesNotContain("FindObjectsOfType<TMP_Text>(true)", refresh);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AbyssMod.Tests", "AbyssMod.Tests.csproj")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
