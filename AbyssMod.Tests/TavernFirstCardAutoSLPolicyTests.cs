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
    public void Catalog_returns_exact_missing_effect_error_when_dealt_card_references_missing_effect()
    {
        var effectsById = new Dictionary<long, TavernCardEffect>
        {
            [1] = new(targetType: 0, effectType: 20, effectParam: 1),
        };
        TavernCardMasterRow[] cards =
        [
            new(Id: 21000, EffectId1: 1, EffectId2: 100, EffectId3: 0),
        ];

        TavernCardEffectCatalog? catalog = TavernCardEffectCatalog.Build(
            cards,
            effectsById,
            out string buildError
        );

        Assert.NotNull(catalog);
        Assert.Empty(buildError);
        Assert.False(catalog.TryResolveCardEffects(21000, out var effects, out string cardError));
        Assert.Empty(effects);
        Assert.Equal("missing-m-tavern-card-effect:100:card=21000", cardError);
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
