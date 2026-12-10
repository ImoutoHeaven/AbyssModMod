using AbyssMod.Services;
using System.Text.Json;
using Xunit;

namespace AbyssMod.Tests;

public class NovelScenarioCandidateCollectorTests
{
    [Fact]
    public void Collects_the_whole_scenes_text_without_names_or_asset_arguments()
    {
        IReadOnlyList<string>[] rows =
        [
            ["message", "ヴェスペラ", "本文です", "chara_asset"],
            ["l2dmessage", "ルディア", "二行目だよ", "l2d_asset"],
            ["dotmessage", "mob", "吹き出しです", "voice"],
            ["asyncdotmessage", "mob", "非同期の吹き出し", "voice"],
            ["messagetextcenter", "", "中央の文章", ""],
            ["messagetextunder", "", "下側の文章", ""],
            ["message", "", "決定", ""],
            ["select", "分岐ラベル", "選択肢ふたつ"],
            ["charaload", "日本語アセット名"],
            ["message", "", "fade_in", ""],
            ["message", "別の名前", "本文です", "chara_asset"],
        ];

        Assert.Equal(
            [
                "本文です",
                "二行目だよ",
                "吹き出しです",
                "非同期の吹き出し",
                "中央の文章",
                "下側の文章",
                "選択肢ふたつ",
            ],
            NovelScenarioCandidateCollector.Collect(rows)
        );
    }

    [Fact]
    public void Capture_preserves_the_complete_script_while_candidates_remain_kana_only()
    {
        IReadOnlyList<string>[] rows =
        [
            ["charaload", "vespera", "ヴェスペラ"],
            ["message", "ヴェスペラ", "本文です", "voice_001"],
            ["wait", "500"],
            ["message", "司令官", "纯汉字", ""],
        ];

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(rows, isComplete: true);

        Assert.True(scene.IsComplete);
        Assert.Equal(rows, scene.Rows);
        Assert.Equal(["本文です"], scene.Candidates);
    }

    [Fact]
    public void Script_protocol_round_trips_ids_and_runtime_tokens()
    {
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [
                ["charaload", "vespera", "ヴェスペラ"],
                ["message", "ヴェスペラ", "おかえり、<user><br>待っていたぞ。", "voice_001"],
                ["select", "next", "続ける"],
            ],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "hmr_11120100011",
            scene,
            [
                new NovelScriptTranslationTarget(
                    "おかえり、<user><br>待っていたぞ。",
                    "おかえり、<user><br>待っていたぞ。"
                ),
                new NovelScriptTranslationTarget("続ける", "続ける"),
            ]
        );

        using JsonDocument request = JsonDocument.Parse(batch.Prompt);
        JsonElement root = request.RootElement;
        Assert.Equal("hmr_11120100011", root.GetProperty("sceneId").GetString());
        Assert.Equal("charaload", root.GetProperty("scene")[0].GetProperty("fields")[0].GetString());
        Assert.Equal("ヴェスペラ", root.GetProperty("scene")[1].GetProperty("fields")[1].GetString());
        Assert.Equal(2, root.GetProperty("targets").GetArrayLength());
        Assert.Contains(
            "__ABYSS_TOKEN_0__",
            root.GetProperty("targets")[0].GetProperty("source").GetString()
        );

        const string response = """
            {
              "version": 1,
              "translations": [
                { "id": "t0000", "text": "欢迎回来，__ABYSS_TOKEN_0____ABYSS_TOKEN_1__我一直在等你。" },
                { "id": "t0001", "text": "继续" }
              ]
            }
            """;

        Assert.True(batch.TryParseResponse(response, out var translations));
        Assert.Equal(
            "欢迎回来，<user><br>我一直在等你。",
            translations["おかえり、<user><br>待っていたぞ。"]
        );
        Assert.Equal("继续", translations["続ける"]);
    }

    [Fact]
    public void Script_protocol_rejects_missing_or_changed_structure()
    {
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [["message", "ヴェスペラ", "おかえり、<user>"]],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "scene",
            scene,
            [new NovelScriptTranslationTarget("おかえり、<user>", "おかえり、<user>")]
        );

        Assert.False(batch.TryParseResponse(
            """{"version":1,"translations":[]}""",
            out _,
            out string countReason
        ));
        Assert.Equal("count-mismatch expected=1 actual=0", countReason);
        Assert.False(batch.TryParseResponse(
            """{"version":1,"translations":[{"id":"wrong","text":"欢迎回来"}]}""",
            out _,
            out string idReason
        ));
        Assert.Equal("id-mismatch index=0 expected=t0000 actual=wrong", idReason);
        Assert.False(batch.TryParseResponse(
            """{"version":1,"translations":[{"id":"t0000","text":"欢迎回来"}]}""",
            out _,
            out string tokenReason
        ));
        Assert.Equal("token-mismatch id=t0000", tokenReason);
        Assert.False(batch.TryParseResponse("not-json", out _, out string jsonReason));
        Assert.Equal("invalid-json", jsonReason);
    }

    [Fact]
    public void Script_protocol_normalizes_user_and_line_breaks_without_changing_cache_key()
    {
        const string source = "おかえり、%user%\n待っていたぞ。";
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [["message", "ヴェスペラ", source]],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "scene",
            scene,
            [new NovelScriptTranslationTarget(source, source)]
        );

        using JsonDocument request = JsonDocument.Parse(batch.Prompt);
        Assert.Equal(
            "おかえり、<user><br>待っていたぞ。",
            request.RootElement.GetProperty("scene")[0].GetProperty("fields")[2].GetString()
        );
        Assert.Equal(
            "おかえり、__ABYSS_TOKEN_0____ABYSS_TOKEN_1__待っていたぞ。",
            request.RootElement.GetProperty("targets")[0].GetProperty("source").GetString()
        );

        Assert.True(batch.TryParseResponse(
            """{"version":1,"translations":[{"id":"t0000","text":"欢迎回来，__ABYSS_TOKEN_0____ABYSS_TOKEN_1__我一直在等你。"}]}""",
            out var translations
        ));
        Assert.Equal("欢迎回来，<user><br>我一直在等你。", translations[source]);
    }

    [Fact]
    public void Scene_coalescer_holds_templates_until_dispatch_lease_releases()
    {
        var coalescer = new NovelScriptSceneCoalescer();
        NovelScenarioSnapshot shortScene = NovelScenarioCandidateCollector.Capture(
            [["message", "A", "短い10回"]],
            isComplete: true
        );
        NovelScenarioSnapshot fullScene = NovelScenarioCandidateCollector.Capture(
            [
                ["message", "A", "短い10回"],
                ["message", "B", "長い場面です"],
            ],
            isComplete: true
        );
        NovelScenarioSnapshot largerButIncomplete = NovelScenarioCandidateCollector.Capture(
            [
                ["message", "A", "短い10回"],
                ["message", "B", "長い場面です"],
                ["message", "C", "未完成です"],
            ],
            isComplete: false
        );

        int generation1 = coalescer.Submit("scene", shortScene, shortScene.Candidates, out _);
        Assert.True(coalescer.IsHolding("短い{0}回"));

        int generation2 = coalescer.Submit("scene", fullScene, fullScene.Candidates, out _);
        Assert.True(coalescer.IsHolding("長い場面です"));

        int generation3 = coalescer.Submit(
            "scene",
            largerButIncomplete,
            largerButIncomplete.Candidates,
            out int selectedRows
        );
        Assert.False(coalescer.IsHolding("未完成です"));

        Assert.False(coalescer.TryBeginDispatch("scene", generation1, out _, out _));
        Assert.False(coalescer.TryBeginDispatch("scene", generation2, out _, out _));
        Assert.True(
            coalescer.TryBeginDispatch("scene", generation3, out var work, out var lease)
        );
        Assert.NotNull(work);
        Assert.NotNull(lease);
        Assert.Equal(2, selectedRows);
        Assert.True(work.Scene.IsComplete);
        Assert.Equal(fullScene.Candidates, work.Candidates);

        // Templates remain held during PrepareNovelScene until reservations take over.
        Assert.True(coalescer.IsHolding("短い{0}回"));
        Assert.True(coalescer.IsHolding("長い場面です"));

        lease!.Dispose();
        Assert.False(coalescer.IsHolding("短い{0}回"));
        Assert.False(coalescer.IsHolding("長い場面です"));
    }

    [Theory]
    [InlineData(NovelMachineTranslationMode.Script, "openai", true, true)]
    [InlineData(NovelMachineTranslationMode.Script, "ollama", true, true)]
    [InlineData(NovelMachineTranslationMode.Sentence, "openai", true, false)]
    [InlineData(NovelMachineTranslationMode.Script, "sugoi", true, false)]
    [InlineData(NovelMachineTranslationMode.Script, "libre", true, false)]
    [InlineData(NovelMachineTranslationMode.Script, "openai", false, false)]
    public void Script_mode_requires_a_complete_scene_and_chat_engine(
        NovelMachineTranslationMode mode,
        string engine,
        bool complete,
        bool expected
    )
    {
        Assert.Equal(expected, NovelScriptTranslationProtocol.CanUse(mode, engine, complete));
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(3, 4)]
    [InlineData(5, 6)]
    public void Script_mode_retries_at_least_three_times_before_sentence_fallback(
        int configuredRetries,
        int expectedAttempts
    )
    {
        Assert.Equal(
            expectedAttempts,
            NovelScriptTranslationProtocol.GetMaximumAttempts(configuredRetries)
        );
    }

    [Fact]
    public void Script_retry_prompt_carries_the_last_rejection_reason_and_full_scene()
    {
        const string scenePrompt = "{\"version\":1,\"scene\":[]}";

        Assert.Equal(
            scenePrompt,
            NovelScriptTranslationProtocol.BuildRetryPrompt(scenePrompt, previousFailure: null)
        );
        string retryPrompt = NovelScriptTranslationProtocol.BuildRetryPrompt(
            scenePrompt,
            "token-mismatch id=t0042"
        );
        Assert.Contains("token-mismatch id=t0042", retryPrompt);
        Assert.EndsWith(scenePrompt, retryPrompt);
    }

    [Fact]
    public void Script_retry_registry_survives_restart_and_guards_against_concurrent_failures()
    {
        var registry = new NovelScriptRetryRegistry();
        Assert.True(registry.Mark("hmr_11120100031"));
        long startEpoch = registry.GetFailureEpoch("hmr_11120100031");

        // A second concurrent capture of the same scene fails before the first finishes.
        Assert.False(registry.Mark("hmr_11120100031"));
        Assert.False(registry.TryComplete("hmr_11120100031", startEpoch));
        Assert.True(registry.Contains("hmr_11120100031"));

        long latestEpoch = registry.GetFailureEpoch("hmr_11120100031");
        Assert.True(registry.TryComplete("hmr_11120100031", latestEpoch));
        Assert.False(registry.Contains("hmr_11120100031"));

        Assert.True(registry.Mark("hmr_11120100031"));
        Assert.True(NovelScriptRetryRegistry.TryDeserialize(
            registry.Serialize(),
            out var restored
        ));
        Assert.True(restored.Contains("hmr_11120100031"));
        Assert.True(restored.Complete("hmr_11120100031"));
        Assert.False(restored.Contains("hmr_11120100031"));
    }

    [Fact]
    public void Create_batches_splits_large_scenes_into_bounded_chunks_with_disjoint_reservations()
    {
        var rows = new List<IReadOnlyList<string>>();
        var targets = new List<NovelScriptTranslationTarget>();
        for (int i = 0; i < 60; i++)
        {
            string line = $"台詞その{i}です";
            var (template, _) = MachineTranslationTemplate.Normalize(line);
            rows.Add(["wait", "100"]);
            rows.Add(["message", "キャラ", line, ""]);
            targets.Add(new NovelScriptTranslationTarget(line, template));
        }

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(rows, isComplete: true);
        var distinctSceneRows = new List<IReadOnlyList<string>>();
        var distinctTargets = new List<NovelScriptTranslationTarget>();
        for (int i = 0; i < 5; i++)
        {
            string line = new string((char)('あ' + i), 3) + "です";
            distinctSceneRows.Add(["charaload", $"c{i}"]);
            distinctSceneRows.Add(["message", "A", line]);
            distinctTargets.Add(new NovelScriptTranslationTarget(line, line));
        }
        NovelScenarioSnapshot distinctScene = NovelScenarioCandidateCollector.Capture(
            distinctSceneRows,
            isComplete: true
        );

        var plans = NovelScriptTranslationBatch.CreateBatches(
            "mas_1001010101",
            distinctScene,
            distinctTargets,
            maxTargetsPerBatch: 2,
            contextPaddingRows: 1
        );

        Assert.Equal(3, plans.Count);
        Assert.Equal(2, plans[0].Batch.TargetCount);
        Assert.Equal(2, plans[1].Batch.TargetCount);
        Assert.Equal(1, plans[2].Batch.TargetCount);

        var seenReserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in plans)
        {
            foreach (string reserved in plan.ReservedTemplates)
                Assert.True(seenReserved.Add(reserved));

            using JsonDocument doc = JsonDocument.Parse(plan.Batch.Prompt);
            Assert.True(doc.RootElement.GetProperty("scene").GetArrayLength() < distinctScene.Rows.Count);
            foreach (JsonElement target in doc.RootElement.GetProperty("targets").EnumerateArray())
                Assert.NotEmpty(target.GetProperty("occurrences").EnumerateArray());
        }

        // Duplicate normalized templates ("台詞その{0}です") stay grouped in one batch.
        var groupedPlans = NovelScriptTranslationBatch.CreateBatches(
            "mas_1001010101",
            scene,
            targets,
            maxTargetsPerBatch: 2
        );
        Assert.Single(groupedPlans);
        Assert.Equal(1, groupedPlans[0].Batch.TargetCount);
        Assert.Equal(60, groupedPlans[0].FallbackCandidates.Count);

        // Even when targets fit in a single batch (e.g. 1 repeated line in a large scene),
        // CreateBatches slices surrounding rows across all occurrences of that target.
        var sparseRows = new List<IReadOnlyList<string>>();
        for (int i = 0; i < 80; i++)
            sparseRows.Add(["wait", $"{i}"]);
        sparseRows[20] = ["message", "A", "繰り返す台詞"];
        sparseRows[35] = ["message", "A", "繰り返す台詞"];
        NovelScenarioSnapshot sparseScene = NovelScenarioCandidateCollector.Capture(
            sparseRows,
            isComplete: true
        );
        var singleSliced = NovelScriptTranslationBatch.CreateBatches(
            "mas_1001010101",
            sparseScene,
            [new NovelScriptTranslationTarget("繰り返す台詞", "繰り返す台詞")],
            maxTargetsPerBatch: 24,
            contextPaddingRows: 4
        );
        Assert.Single(singleSliced);
        using JsonDocument slicedDoc = JsonDocument.Parse(singleSliced[0].Batch.Prompt);
        Assert.Equal(24, slicedDoc.RootElement.GetProperty("scene").GetArrayLength());
        Assert.Equal(
            2,
            slicedDoc.RootElement
                .GetProperty("targets")[0]
                .GetProperty("occurrences")
                .GetArrayLength()
        );
    }

    [Fact]
    public void Filter_candidates_tracks_active_file_segment_for_repeated_dialogue()
    {
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [
                ["file", "mas_1001010101"],
                ["message", "A", "専用の一行目", ""],
                ["message", "A", "な、何よ？", ""],
                ["sectionbreak", "2"],
                ["file", "mas_1001010102"],
                ["message", "A", "な、何よ？", ""],
                ["message", "A", "二幕目の台詞", ""],
            ],
            isComplete: true
        );

        var sub1Static = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["専用の一行目"] = "第一幕专属台词",
            ["な、何よ？"] = "干、干嘛呀？",
        };

        var (unresolved, staticHits, knownHits) = NovelScenarioCandidateCollector.FilterCandidates(
            "mas_1001010101",
            scene,
            (activeId, text) =>
                activeId == "mas_1001010101"
                && sub1Static.TryGetValue(text, out string? value)
                && !string.IsNullOrEmpty(value),
            static _ => false
        );

        Assert.Equal(1, staticHits);
        Assert.Equal(0, knownHits);
        Assert.Equal(["な、何よ？", "二幕目の台詞"], unresolved);
    }

    [Fact]
    public void Script_protocol_keeps_valid_entries_when_one_entry_drops_a_token()
    {
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [
                ["message", "A", "こんにちは"],
                ["message", "A", "おかえり、<user>"],
                ["message", "A", "さようなら"],
            ],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "scene",
            scene,
            [
                new NovelScriptTranslationTarget("こんにちは", "こんにちは"),
                new NovelScriptTranslationTarget("おかえり、<user>", "おかえり、<user>"),
                new NovelScriptTranslationTarget("さようなら", "さようなら"),
            ]
        );

        const string response = """
            {
              "version": 1,
              "translations": [
                { "id": "t0000", "text": "你好" },
                { "id": "t0001", "text": "欢迎回来" },
                { "id": "t0002", "text": "再见" }
              ]
            }
            """;

        Assert.True(batch.TryParseResponse(response, out var translations, out string reason));
        Assert.Equal("ok", reason);
        Assert.Equal(2, translations.Count);
        Assert.Equal("你好", translations["こんにちは"]);
        Assert.Equal("再见", translations["さようなら"]);
        Assert.False(translations.ContainsKey("おかえり、<user>"));
    }

    [Fact]
    public void Collect_scene_ids_and_command_parsing_trim_whitespace_and_deduplicate_segments()
    {
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [
                [" file ", " evs_10300050201 "],
                [" message ", "A", "一行目の台詞", ""],
                ["file", "evs_10300050202"],
                [" select ", "branch", "選択肢です"],
                ["file", "evs_10300050201"],
            ],
            isComplete: true
        );

        Assert.Equal(
            ["evs_10300050201", "evs_10300050202"],
            NovelScenarioCandidateCollector.CollectSceneIds(" evs_10300050201 ", scene)
        );
        Assert.Equal(["一行目の台詞", "選択肢です"], scene.Candidates);

        var (unresolved, staticHits, knownHits) = NovelScenarioCandidateCollector.FilterCandidates(
            "evs_10300050201",
            scene,
            (activeId, text) => activeId == "evs_10300050201" && text == "一行目の台詞",
            static _ => false
        );

        Assert.Equal(1, staticHits);
        Assert.Equal(0, knownHits);
        Assert.Equal(["選択肢です"], unresolved);
    }
}
