using System.Collections.Generic;
using AbyssMod.Services;
using Xunit;

namespace AbyssMod.Tests;

public class TavernFirstCardAutoSLPolicyTests
{
    [Fact]
    public void Rate_resolution_uses_the_first_ValueRate_effect_like_native_GetValueRate()
    {
        var card = new TavernCardCandidate(
            serverCardId: 9003,
            masterCardId: 7003,
            effects:
            [
                new TavernCardEffect(targetType: 0, effectType: 20, effectParam: 1),
                // First native ValueRate is a 10% floor effect and therefore rejects the card.
                new TavernCardEffect(targetType: 102, effectType: 10, effectParam: 100),
                new TavernCardEffect(targetType: 1, effectType: 10, effectParam: 50),
            ]
        );

        TavernFirstCardEvaluation evaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [card],
            TavernFirstCardTarget.Cook
        );

        Assert.True(evaluation.ShouldRetry);
        Assert.Empty(evaluation.Matches);
    }

    [Fact]
    public void Category_resolution_uses_the_first_AddCategory_effect_like_native_GetCategory()
    {
        var card = new TavernCardCandidate(
            serverCardId: 9002,
            masterCardId: 7002,
            effects:
            [
                new TavernCardEffect(targetType: 0, effectType: 20, effectParam: 1),
                new TavernCardEffect(targetType: 0, effectType: 20, effectParam: 2),
                new TavernCardEffect(targetType: 1, effectType: 10, effectParam: 50),
            ]
        );

        TavernFirstCardEvaluation evaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [card],
            TavernFirstCardTarget.Waitress
        );

        Assert.True(evaluation.ShouldRetry);
        Assert.Empty(evaluation.Matches);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public void Only_zero_native_selected_count_is_the_first_card_turn(
        int selectedCount,
        bool expected
    )
    {
        Assert.Equal(
            expected,
            TavernFirstCardAutoSLPolicy.IsFirstCardTurn(selectedCount)
        );
    }

    [Theory]
    [InlineData("off", TavernFirstCardTarget.Off)]
    [InlineData("cook", TavernFirstCardTarget.Cook)]
    [InlineData("waitress", TavernFirstCardTarget.Waitress)]
    [InlineData("drink", TavernFirstCardTarget.Drink)]
    public void Config_uses_the_native_tavern_category_words(
        string configured,
        TavernFirstCardTarget expected
    )
    {
        Assert.True(TavernFirstCardAutoSLPolicy.TryParseTarget(configured, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Off_accepts_the_server_response_without_a_reroll()
    {
        TavernFirstCardEvaluation evaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [],
            TavernFirstCardTarget.Off
        );

        Assert.False(evaluation.ShouldRetry);
        Assert.Empty(evaluation.Matches);
    }

    [Fact]
    public void Fresh_native_cook_five_percent_all_card_stops_the_first_turn_reroll()
    {
        var card = new TavernCardCandidate(
            serverCardId: 9001,
            masterCardId: 7001,
            effects:
            [
                // Fresh native decomp: AddCategory=20 and Cook=1.
                new TavernCardEffect(targetType: 0, effectType: 20, effectParam: 1),
                // Fresh native decomp: All=1, ValueRate=10, and 5%=50/1000.
                new TavernCardEffect(targetType: 1, effectType: 10, effectParam: 50),
            ]
        );

        TavernFirstCardEvaluation evaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [card],
            TavernFirstCardTarget.Cook
        );

        Assert.False(evaluation.ShouldRetry);
        Assert.Equal(7001, Assert.Single(evaluation.Matches).MasterCardId);
    }

    [Fact]
    public void Catalog_isolates_unrelated_dangling_effect_and_resolves_valid_cards()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 0, effectType: 20, effectParam: 1),
            [2] = new(targetType: 1, effectType: 10, effectParam: 50),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 7001, EffectId1: 1, EffectId2: 2, EffectId3: 0),
            new(Id: 21000, EffectId1: 100, EffectId2: 0, EffectId3: 0),
        ];

        TavernCardEffectCatalog? catalog = TavernCardEffectCatalog.Build(
            cards,
            effectsById,
            out string buildError
        );

        Assert.NotNull(catalog);
        Assert.Empty(buildError);
        Assert.True(catalog.TryResolveCardEffects(7001, out var validEffects, out string validError));
        Assert.Empty(validError);
        Assert.Equal(2, validEffects.Count);
        Assert.Equal(20, validEffects[0].EffectType);
        Assert.Equal(10, validEffects[1].EffectType);
        Assert.Contains("card=21000:effect=100", catalog.FormatUnresolvedSummary());
    }

    [Fact]
    public void Catalog_keeps_resolved_effects_when_optional_effect_id_is_missing()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 0, effectType: 20, effectParam: 1),
            [2] = new(targetType: 102, effectType: 10, effectParam: 200),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 31039, EffectId1: 1, EffectId2: 2, EffectId3: 100),
        ];

        TavernCardEffectCatalog? catalog = TavernCardEffectCatalog.Build(
            cards,
            effectsById,
            out string buildError
        );

        Assert.NotNull(catalog);
        Assert.Empty(buildError);
        Assert.True(catalog.TryResolveCardEffects(31039, out var effects, out string cardError));
        Assert.Empty(cardError);
        Assert.Equal(2, effects.Count);
        Assert.Equal(20, effects[0].EffectType);
        Assert.Equal(10, effects[1].EffectType);
        Assert.Equal(200, effects[1].EffectParam);
        var ignoredEntry = Assert.Single(catalog.IgnoredEffectIdsByCardId);
        Assert.Equal(31039, ignoredEntry.Key);
        Assert.Equal([100], ignoredEntry.Value);
        Assert.Contains("card=31039:ignored=100", catalog.FormatIgnoredEffectsSummary());
        Assert.Empty(catalog.MissingEffectByCardId);
    }

    [Fact]
    public void Catalog_fails_open_when_card_has_zero_resolved_effects()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 0, effectType: 20, effectParam: 1),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 21000, EffectId1: 100, EffectId2: 0, EffectId3: 0),
            new(Id: 21001, EffectId1: 0, EffectId2: 0, EffectId3: 0),
        ];

        TavernCardEffectCatalog? catalog = TavernCardEffectCatalog.Build(
            cards,
            effectsById,
            out string buildError
        );

        Assert.NotNull(catalog);
        Assert.Empty(buildError);
        Assert.False(catalog.TryResolveCardEffects(21000, out var missingEffects, out string missingError));
        Assert.Empty(missingEffects);
        Assert.Equal("missing-m-tavern-card-effect:100:card=21000", missingError);

        Assert.False(catalog.TryResolveCardEffects(21001, out var emptyEffects, out string emptyError));
        Assert.Empty(emptyEffects);
        Assert.Equal("missing-m-tavern-card:21001", emptyError);
    }

    [Fact]
    public void Normal_pool_matches_only_all_five_percent_and_retries_floor_or_single_room_cards()
    {
        var allFivePercentCook = new TavernCardEffect[]
        {
            new(targetType: 0, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            new(targetType: 1, effectType: 10, effectParam: 50),
        };
        var floorTenPercentCook = new TavernCardEffect[]
        {
            new(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            new(targetType: 102, effectType: 10, effectParam: 100),
        };
        var floorFivePercentCook = new TavernCardEffect[]
        {
            new(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            new(targetType: 102, effectType: 10, effectParam: 50),
        };
        var singleRoomTwentyPercentCook = new TavernCardEffect[]
        {
            new(targetType: 101, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            new(targetType: 101, effectType: 10, effectParam: 200),
        };
        var floorTwentyPercentCook = new TavernCardEffect[]
        {
            new(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            new(targetType: 102, effectType: 10, effectParam: 200),
        };

        TavernFirstCardMatchMode mode = TavernFirstCardAutoSLPolicy.ResolveMatchMode(
            [allFivePercentCook, floorTenPercentCook, floorTwentyPercentCook],
            TavernFirstCardTarget.Cook
        );
        Assert.Equal(TavernFirstCardMatchMode.AllFivePercent, mode);
        Assert.Equal("all-5%", TavernFirstCardAutoSLPolicy.FormatMatchMode(mode));

        TavernFirstCardEvaluation nonMatchEval = TavernFirstCardAutoSLPolicy.Evaluate(
            [
                new TavernCardCandidate(1, 1001, floorTenPercentCook),
                new TavernCardCandidate(2, 1002, floorFivePercentCook),
                new TavernCardCandidate(3, 1003, singleRoomTwentyPercentCook),
            ],
            TavernFirstCardTarget.Cook,
            mode
        );
        Assert.True(nonMatchEval.ShouldRetry);
        Assert.Empty(nonMatchEval.Matches);

        TavernFirstCardEvaluation matchEval = TavernFirstCardAutoSLPolicy.Evaluate(
            [
                new TavernCardCandidate(1, 1001, floorTenPercentCook),
                new TavernCardCandidate(2, 1002, allFivePercentCook),
            ],
            TavernFirstCardTarget.Cook,
            mode
        );
        Assert.False(matchEval.ShouldRetry);
        Assert.Equal(1002, Assert.Single(matchEval.Matches).MasterCardId);
    }

    [Fact]
    public void Campaign_pool_without_all_five_percent_matches_floor_twenty_percent_for_target()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            [2] = new(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Waitress),
            [3] = new(targetType: 101, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            [10] = new(targetType: 102, effectType: 10, effectParam: 200),
            [11] = new(targetType: 101, effectType: 10, effectParam: 200),
            [12] = new(targetType: 102, effectType: 10, effectParam: 100),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 31027, EffectId1: 1, EffectId2: 10, EffectId3: 100), // Lv3 Floor +20% Cook (dangling e3=100)
            new(Id: 31028, EffectId1: 2, EffectId2: 10, EffectId3: 100), // Lv3 Floor +20% Waitress
            new(Id: 21001, EffectId1: 3, EffectId2: 11, EffectId3: 100), // Lv2 Single-room +20% Cook
            new(Id: 21002, EffectId1: 1, EffectId2: 12, EffectId3: 100), // Lv2 Floor +10% Cook
        ];
        TavernCampaignMasterRow[] campaigns =
        [
            new(Id: 100, CardSetId: 100),
        ];
        TavernCardLevelMasterRow[] cardLevels =
        [
            new(MasterCardId: 31027, CardSetId: 100),
            new(MasterCardId: 31028, CardSetId: 100),
            new(MasterCardId: 21001, CardSetId: 100),
            new(MasterCardId: 21002, CardSetId: 100),
        ];

        TavernCardEffectCatalog? effectCatalog = TavernCardEffectCatalog.Build(cards, effectsById, out string effectError);
        Assert.NotNull(effectCatalog);
        Assert.Empty(effectError);
        TavernCardPoolCatalog? poolCatalog = TavernCardPoolCatalog.Build(campaigns, cardLevels, out string poolError);
        Assert.NotNull(poolCatalog);
        Assert.Empty(poolError);

        Assert.True(poolCatalog.TryResolveCardSetId(campaignId: 0, out int normalSetId));
        Assert.Equal(0, normalSetId);
        Assert.True(poolCatalog.TryResolveCardSetId(campaignId: 100, out int campaignSetId));
        Assert.Equal(100, campaignSetId);
        Assert.False(poolCatalog.TryResolveCardSetId(campaignId: 999, out _));

        var poolEffects = poolCatalog.GetPoolCardEffects(campaignSetId, effectCatalog);
        TavernFirstCardMatchMode mode = TavernFirstCardAutoSLPolicy.ResolveMatchMode(
            poolEffects,
            TavernFirstCardTarget.Cook
        );
        Assert.Equal(TavernFirstCardMatchMode.CampaignFloorTwentyPercent, mode);
        Assert.Equal("campaign-floor-20%", TavernFirstCardAutoSLPolicy.FormatMatchMode(mode));

        Assert.True(effectCatalog.TryResolveCardEffects(31027, out var cookFloor20, out _));
        Assert.True(effectCatalog.TryResolveCardEffects(31028, out var waitressFloor20, out _));
        Assert.True(effectCatalog.TryResolveCardEffects(21001, out var cookSingle20, out _));
        Assert.True(effectCatalog.TryResolveCardEffects(21002, out var cookFloor10, out _));

        TavernFirstCardEvaluation retryEval = TavernFirstCardAutoSLPolicy.Evaluate(
            [
                new TavernCardCandidate(1, 31028, waitressFloor20),
                new TavernCardCandidate(2, 21001, cookSingle20),
                new TavernCardCandidate(3, 21002, cookFloor10),
            ],
            TavernFirstCardTarget.Cook,
            mode
        );
        Assert.True(retryEval.ShouldRetry);
        Assert.Empty(retryEval.Matches);

        TavernFirstCardEvaluation acceptEval = TavernFirstCardAutoSLPolicy.Evaluate(
            [
                new TavernCardCandidate(1, 31028, waitressFloor20),
                new TavernCardCandidate(2, 31027, cookFloor20),
            ],
            TavernFirstCardTarget.Cook,
            mode
        );
        Assert.False(acceptEval.ShouldRetry);
        Assert.Equal(31027, Assert.Single(acceptEval.Matches).MasterCardId);
    }

    [Fact]
    public void Campaign_floor_twenty_percent_requires_target_type_102_on_add_category()
    {
        var wrongCategoryTargetTypeCard = new TavernCardCandidate(
            serverCardId: 10,
            masterCardId: 31099,
            effects:
            [
                // AddCategory has TargetType != 102, so it must NOT match CampaignFloorTwentyPercent.
                new TavernCardEffect(targetType: 0, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
                new TavernCardEffect(targetType: 102, effectType: 10, effectParam: 200),
            ]
        );
        var validFloorCard = new TavernCardCandidate(
            serverCardId: 11,
            masterCardId: 31027,
            effects:
            [
                new TavernCardEffect(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
                new TavernCardEffect(targetType: 102, effectType: 10, effectParam: 200),
            ]
        );

        TavernFirstCardEvaluation evaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [wrongCategoryTargetTypeCard],
            TavernFirstCardTarget.Cook,
            TavernFirstCardMatchMode.CampaignFloorTwentyPercent
        );
        Assert.True(evaluation.ShouldRetry);
        Assert.Empty(evaluation.Matches);

        TavernFirstCardEvaluation mixedEvaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [wrongCategoryTargetTypeCard, validFloorCard],
            TavernFirstCardTarget.Cook,
            TavernFirstCardMatchMode.CampaignFloorTwentyPercent
        );
        Assert.False(mixedEvaluation.ShouldRetry);
        Assert.Equal(31027, Assert.Single(mixedEvaluation.Matches).MasterCardId);
    }

    [Fact]
    public void Pool_resolution_infers_unique_campaign_card_set_when_campaign_id_is_zero()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 102, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            [2] = new(targetType: 102, effectType: 10, effectParam: 200),
            [3] = new(targetType: 0, effectType: 20, effectParam: (int)TavernFirstCardTarget.Cook),
            [4] = new(targetType: 1, effectType: 10, effectParam: 50),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 7001, EffectId1: 3, EffectId2: 4, EffectId3: 0),
            new(Id: 31038, EffectId1: 1, EffectId2: 2, EffectId3: 100),
            new(Id: 31039, EffectId1: 1, EffectId2: 2, EffectId3: 100),
        ];
        TavernCampaignMasterRow[] campaigns =
        [
            new(Id: 100, CardSetId: 100),
        ];
        TavernCardLevelMasterRow[] cardLevels =
        [
            new(MasterCardId: 7001, CardSetId: 0),
            new(MasterCardId: 31038, CardSetId: 100),
            new(MasterCardId: 31039, CardSetId: 100),
        ];

        TavernCardEffectCatalog? effectCatalog = TavernCardEffectCatalog.Build(cards, effectsById, out string effectError);
        Assert.NotNull(effectCatalog);
        Assert.Empty(effectError);
        TavernCardPoolCatalog? poolCatalog = TavernCardPoolCatalog.Build(campaigns, cardLevels, out string poolError);
        Assert.NotNull(poolCatalog);
        Assert.Empty(poolError);

        Assert.True(poolCatalog.TryResolveCardSetId(campaignId: 0, [31039, 31038], out int inferredSetId));
        Assert.Equal(100, inferredSetId);

        var poolEffects = poolCatalog.GetPoolCardEffects(inferredSetId, effectCatalog);
        TavernFirstCardMatchMode mode = TavernFirstCardAutoSLPolicy.ResolveMatchMode(
            poolEffects,
            TavernFirstCardTarget.Cook
        );
        Assert.Equal(TavernFirstCardMatchMode.CampaignFloorTwentyPercent, mode);
        Assert.Equal("campaign-floor-20%", TavernFirstCardAutoSLPolicy.FormatMatchMode(mode));
    }

    [Fact]
    public void Unmatchable_future_pool_fails_open_without_retrying()
    {
        var singleRoomOnly = new TavernCardEffect[]
        {
            new(targetType: 101, effectType: 20, effectParam: (int)TavernFirstCardTarget.Drink),
            new(targetType: 101, effectType: 10, effectParam: 150),
        };

        TavernFirstCardMatchMode mode = TavernFirstCardAutoSLPolicy.ResolveMatchMode(
            [singleRoomOnly],
            TavernFirstCardTarget.Drink
        );
        Assert.Equal(TavernFirstCardMatchMode.UnmatchablePool, mode);
        Assert.Equal("unmatchable-pool-fail-open", TavernFirstCardAutoSLPolicy.FormatMatchMode(mode));

        TavernFirstCardEvaluation evaluation = TavernFirstCardAutoSLPolicy.Evaluate(
            [new TavernCardCandidate(1, 5001, singleRoomOnly)],
            TavernFirstCardTarget.Drink,
            mode
        );
        Assert.False(evaluation.ShouldRetry);
        Assert.Empty(evaluation.Matches);
        Assert.Equal(TavernFirstCardMatchMode.UnmatchablePool, evaluation.MatchMode);
    }

    [Fact]
    public void Catalog_preserves_missing_cache_and_missing_card_errors()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 0, effectType: 20, effectParam: 1),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 7001, EffectId1: 1, EffectId2: 0, EffectId3: 0),
        ];

        Assert.Null(
            TavernCardEffectCatalog.Build([], effectsById, out string emptyCardsError)
        );
        Assert.Equal("missing-m-tavern-cards-cache", emptyCardsError);

        Assert.Null(
            TavernCardEffectCatalog.Build(
                cards,
                new Dictionary<long, TavernCardEffect>(),
                out string emptyEffectsError
            )
        );
        Assert.Equal("missing-m-tavern-card-effects-cache", emptyEffectsError);

        TavernCardEffectCatalog? catalog = TavernCardEffectCatalog.Build(
            cards,
            effectsById,
            out string buildError
        );
        Assert.NotNull(catalog);
        Assert.Empty(buildError);
        Assert.False(catalog.TryResolveCardEffects(99999, out _, out string missingCardError));
        Assert.Equal("missing-m-tavern-card:99999", missingCardError);
    }
}
