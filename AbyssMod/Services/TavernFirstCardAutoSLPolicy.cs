#nullable enable

using System;
using System.Collections.Generic;

namespace AbyssMod.Services;

public static class TavernFirstCardHookPlan
{
    public const string InterceptionType = "Project.Tavern.Top.GameViewController";
    public const string InterceptionMethod = "CreateGameData";
    public const bool InterceptsStaticGenericUniTask = false;

    public static bool IsNativeAbiSafe =>
        InterceptionType == "Project.Tavern.Top.GameViewController"
        && InterceptionMethod == "CreateGameData"
        && !InterceptsStaticGenericUniTask;
}

public enum TavernFirstCardTarget
{
    Off = 0,
    Cook = 1,
    Waitress = 2,
    Drink = 3,
}

public enum TavernFirstCardMatchMode
{
    Off = 0,
    AllFivePercent = 1,
    CampaignFloorTwentyPercent = 2,
    UnmatchablePool = 3,
}

public readonly record struct TavernCardEffect
{
    public int TargetType { get; }
    public int EffectType { get; }
    public int EffectParam { get; }

    public TavernCardEffect(int targetType, int effectType, int effectParam)
    {
        TargetType = targetType;
        EffectType = effectType;
        EffectParam = effectParam;
    }
}

public readonly record struct TavernCardMasterRow(
    long Id,
    int EffectId1,
    int EffectId2,
    int EffectId3
);

public readonly record struct TavernCampaignMasterRow(
    long Id,
    int CardSetId
);

public readonly record struct TavernCardLevelMasterRow(
    long MasterCardId,
    int CardSetId
);

public sealed class TavernCardEffectCatalog
{
    public IReadOnlyDictionary<long, IReadOnlyList<TavernCardEffect>> EffectsByCardId { get; }
    public IReadOnlyDictionary<long, int> MissingEffectByCardId { get; }
    public IReadOnlyDictionary<long, IReadOnlyList<int>> IgnoredEffectIdsByCardId { get; }

    private TavernCardEffectCatalog(
        IReadOnlyDictionary<long, IReadOnlyList<TavernCardEffect>> effectsByCardId,
        IReadOnlyDictionary<long, int> missingEffectByCardId,
        IReadOnlyDictionary<long, IReadOnlyList<int>> ignoredEffectIdsByCardId
    )
    {
        EffectsByCardId = effectsByCardId;
        MissingEffectByCardId = missingEffectByCardId;
        IgnoredEffectIdsByCardId = ignoredEffectIdsByCardId;
    }

    public static TavernCardEffectCatalog? Build(
        IReadOnlyList<TavernCardMasterRow> cards,
        IReadOnlyDictionary<long, TavernCardEffect> effectsById,
        out string error
    )
    {
        if (cards == null || cards.Count == 0)
        {
            error = "missing-m-tavern-cards-cache";
            return null;
        }
        if (effectsById == null || effectsById.Count == 0)
        {
            error = "missing-m-tavern-card-effects-cache";
            return null;
        }

        var loaded = new Dictionary<long, IReadOnlyList<TavernCardEffect>>();
        var missingByCard = new Dictionary<long, int>();
        var ignoredByCard = new Dictionary<long, IReadOnlyList<int>>();
        for (int i = 0; i < cards.Count; i++)
        {
            TavernCardMasterRow row = cards[i];
            int[] effectIds = [row.EffectId1, row.EffectId2, row.EffectId3];
            var cardEffects = new List<TavernCardEffect>(effectIds.Length);
            List<int>? ignoredMissingEffects = null;
            int? missingEffectId = null;
            foreach (int effectId in effectIds)
            {
                if (effectId == 0)
                    continue;
                if (!effectsById.TryGetValue(effectId, out TavernCardEffect effect))
                {
                    missingEffectId ??= effectId;
                    ignoredMissingEffects ??= new List<int>(effectIds.Length);
                    ignoredMissingEffects.Add(effectId);
                    continue;
                }
                cardEffects.Add(effect);
            }

            if (cardEffects.Count > 0)
            {
                missingByCard.Remove(row.Id);
                loaded[row.Id] = cardEffects;
                if (ignoredMissingEffects != null)
                    ignoredByCard[row.Id] = ignoredMissingEffects;
                else
                    ignoredByCard.Remove(row.Id);
            }
            else if (missingEffectId.HasValue)
            {
                loaded.Remove(row.Id);
                ignoredByCard.Remove(row.Id);
                missingByCard[row.Id] = missingEffectId.Value;
            }
            else
            {
                loaded.Remove(row.Id);
                ignoredByCard.Remove(row.Id);
                missingByCard.Remove(row.Id);
            }
        }

        error = string.Empty;
        return new TavernCardEffectCatalog(loaded, missingByCard, ignoredByCard);
    }

    public bool TryResolveCardEffects(
        long masterCardId,
        out IReadOnlyList<TavernCardEffect> effects,
        out string error
    )
    {
        if (MissingEffectByCardId.TryGetValue(masterCardId, out int missingEffectId))
        {
            effects = Array.Empty<TavernCardEffect>();
            error = $"missing-m-tavern-card-effect:{missingEffectId}:card={masterCardId}";
            return false;
        }
        if (EffectsByCardId.TryGetValue(masterCardId, out var resolved))
        {
            effects = resolved;
            error = string.Empty;
            return true;
        }

        effects = Array.Empty<TavernCardEffect>();
        error = $"missing-m-tavern-card:{masterCardId}";
        return false;
    }

    public string FormatUnresolvedSummary(int maxSamples = 5)
        => FormatSamples(
            MissingEffectByCardId,
            maxSamples,
            static (cardId, effectId) => $"card={cardId}:effect={effectId}"
        );

    public string FormatIgnoredEffectsSummary(int maxSamples = 5)
        => FormatSamples(
            IgnoredEffectIdsByCardId,
            maxSamples,
            static (cardId, effectIds) => $"card={cardId}:ignored={string.Join("/", effectIds)}"
        );

    private static string FormatSamples<TValue>(
        IReadOnlyDictionary<long, TValue> entries,
        int maxSamples,
        Func<long, TValue, string> formatEntry
    )
    {
        int limit = Math.Max(0, maxSamples);
        if (entries.Count == 0 || limit == 0)
            return "none";

        var samples = new List<string>(Math.Min(limit, entries.Count));
        foreach (var entry in entries)
        {
            if (samples.Count >= limit)
                break;
            samples.Add(formatEntry(entry.Key, entry.Value));
        }

        string suffix = entries.Count > samples.Count
            ? $", ... (+{entries.Count - samples.Count} more)"
            : string.Empty;
        return string.Join(", ", samples) + suffix;
    }
}

public sealed class TavernCardPoolCatalog
{
    private readonly IReadOnlyDictionary<long, int> _cardSetIdByCampaignId;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<long>> _cardIdsByCardSetId;
    private readonly IReadOnlyDictionary<int, HashSet<long>> _cardIdSetsByCardSetId;

    private TavernCardPoolCatalog(
        IReadOnlyDictionary<long, int> cardSetIdByCampaignId,
        IReadOnlyDictionary<int, IReadOnlyList<long>> cardIdsByCardSetId,
        IReadOnlyDictionary<int, HashSet<long>> cardIdSetsByCardSetId
    )
    {
        _cardSetIdByCampaignId = cardSetIdByCampaignId;
        _cardIdsByCardSetId = cardIdsByCardSetId;
        _cardIdSetsByCardSetId = cardIdSetsByCardSetId;
    }

    public static TavernCardPoolCatalog? Build(
        IReadOnlyList<TavernCampaignMasterRow> campaigns,
        IReadOnlyList<TavernCardLevelMasterRow> cardLevels,
        out string error
    )
    {
        if (cardLevels == null || cardLevels.Count == 0)
        {
            error = "missing-m-tavern-card-levels-cache";
            return null;
        }

        var cardSetByCampaign = new Dictionary<long, int>();
        if (campaigns != null)
        {
            for (int i = 0; i < campaigns.Count; i++)
            {
                TavernCampaignMasterRow row = campaigns[i];
                cardSetByCampaign[row.Id] = row.CardSetId;
            }
        }

        var cardIdsBySet = new Dictionary<int, List<long>>();
        var seenBySet = new Dictionary<int, HashSet<long>>();
        for (int i = 0; i < cardLevels.Count; i++)
        {
            TavernCardLevelMasterRow row = cardLevels[i];
            if (!seenBySet.TryGetValue(row.CardSetId, out HashSet<long>? seen))
            {
                seen = new HashSet<long>();
                seenBySet[row.CardSetId] = seen;
                cardIdsBySet[row.CardSetId] = new List<long>();
            }
            if (seen.Add(row.MasterCardId))
                cardIdsBySet[row.CardSetId].Add(row.MasterCardId);
        }

        var readonlyCardIdsBySet = new Dictionary<int, IReadOnlyList<long>>(cardIdsBySet.Count);
        foreach (var entry in cardIdsBySet)
            readonlyCardIdsBySet[entry.Key] = entry.Value;

        error = string.Empty;
        return new TavernCardPoolCatalog(cardSetByCampaign, readonlyCardIdsBySet, seenBySet);
    }

    public bool TryResolveCardSetId(long campaignId, out int cardSetId)
        => TryResolveCardSetId(campaignId, Array.Empty<long>(), out cardSetId);

    public bool TryResolveCardSetId(
        long campaignId,
        IReadOnlyList<long> candidateMasterCardIds,
        out int cardSetId
    )
    {
        if (campaignId <= 0)
        {
            if (candidateMasterCardIds != null && candidateMasterCardIds.Count > 0)
            {
                if (
                    _cardIdSetsByCardSetId.TryGetValue(0, out HashSet<long>? normalSet)
                    && ContainsAll(normalSet, candidateMasterCardIds)
                )
                {
                    cardSetId = 0;
                    return true;
                }

                int? uniqueMatchedSetId = null;
                int matchCount = 0;
                foreach (var entry in _cardIdSetsByCardSetId)
                {
                    if (entry.Key == 0)
                        continue;
                    if (ContainsAll(entry.Value, candidateMasterCardIds))
                    {
                        uniqueMatchedSetId = entry.Key;
                        matchCount++;
                        if (matchCount > 1)
                            break;
                    }
                }

                if (matchCount == 1 && uniqueMatchedSetId.HasValue)
                {
                    cardSetId = uniqueMatchedSetId.Value;
                    return true;
                }
            }

            cardSetId = 0;
            return true;
        }
        return _cardSetIdByCampaignId.TryGetValue(campaignId, out cardSetId);
    }

    private static bool ContainsAll(
        HashSet<long> set,
        IReadOnlyList<long> candidateMasterCardIds
    )
    {
        for (int i = 0; i < candidateMasterCardIds.Count; i++)
        {
            if (!set.Contains(candidateMasterCardIds[i]))
                return false;
        }
        return true;
    }

    public IReadOnlyList<IReadOnlyList<TavernCardEffect>> GetPoolCardEffects(
        int cardSetId,
        TavernCardEffectCatalog effectCatalog
    )
    {
        if (!_cardIdsByCardSetId.TryGetValue(cardSetId, out var cardIds))
            return Array.Empty<IReadOnlyList<TavernCardEffect>>();

        var result = new List<IReadOnlyList<TavernCardEffect>>(cardIds.Count);
        for (int i = 0; i < cardIds.Count; i++)
        {
            if (effectCatalog.EffectsByCardId.TryGetValue(cardIds[i], out var effects))
                result.Add(effects);
        }
        return result;
    }
}

public sealed class TavernCardCandidate
{
    public long ServerCardId { get; }
    public long MasterCardId { get; }
    public IReadOnlyList<TavernCardEffect> Effects { get; }

    public TavernCardCandidate(
        long serverCardId,
        long masterCardId,
        IReadOnlyList<TavernCardEffect> effects
    )
    {
        ServerCardId = serverCardId;
        MasterCardId = masterCardId;
        Effects = effects;
    }
}

public sealed class TavernFirstCardEvaluation
{
    public IReadOnlyList<TavernCardCandidate> Matches { get; }
    public bool ShouldRetry { get; }
    public TavernFirstCardMatchMode MatchMode { get; }

    public TavernFirstCardEvaluation(
        IReadOnlyList<TavernCardCandidate> matches,
        bool shouldRetry,
        TavernFirstCardMatchMode matchMode = TavernFirstCardMatchMode.AllFivePercent
    )
    {
        Matches = matches;
        ShouldRetry = shouldRetry;
        MatchMode = matchMode;
    }
}

public static class TavernFirstCardAutoSLPolicy
{
    private const int TargetTypeAll = 1;
    private const int TargetTypeFloor = 102;
    private const int EffectTypeValueRate = 10;
    private const int EffectTypeAddCategory = 20;
    private const int FivePercentEffectParam = 50;
    private const int TwentyPercentEffectParam = 200;

    public static bool IsFirstCardTurn(int selectedCount) => selectedCount == 0;

    public static string FormatMatchMode(TavernFirstCardMatchMode matchMode) =>
        matchMode switch
        {
            TavernFirstCardMatchMode.Off => "off",
            TavernFirstCardMatchMode.AllFivePercent => "all-5%",
            TavernFirstCardMatchMode.CampaignFloorTwentyPercent => "campaign-floor-20%",
            TavernFirstCardMatchMode.UnmatchablePool => "unmatchable-pool-fail-open",
            _ => matchMode.ToString().ToLowerInvariant(),
        };

    public static bool TryParseTarget(string? configured, out TavernFirstCardTarget target)
    {
        string value = configured?.Trim() ?? string.Empty;
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase))
            target = TavernFirstCardTarget.Off;
        else if (value.Equals("cook", StringComparison.OrdinalIgnoreCase))
            target = TavernFirstCardTarget.Cook;
        else if (value.Equals("waitress", StringComparison.OrdinalIgnoreCase))
            target = TavernFirstCardTarget.Waitress;
        else if (value.Equals("drink", StringComparison.OrdinalIgnoreCase))
            target = TavernFirstCardTarget.Drink;
        else
        {
            target = TavernFirstCardTarget.Off;
            return false;
        }

        return true;
    }

    public static TavernFirstCardMatchMode ResolveMatchMode(
        IReadOnlyList<IReadOnlyList<TavernCardEffect>> poolCardEffects,
        TavernFirstCardTarget target
    )
    {
        if (target == TavernFirstCardTarget.Off)
            return TavernFirstCardMatchMode.Off;

        bool hasAllFivePercent = false;
        bool hasFloorTwentyPercent = false;
        for (int i = 0; i < poolCardEffects.Count; i++)
        {
            IReadOnlyList<TavernCardEffect> effects = poolCardEffects[i];
            if (
                !hasAllFivePercent
                && MatchesTargetCard(
                    effects,
                    target,
                    TargetTypeAll,
                    FivePercentEffectParam,
                    requiredCategoryTargetType: null
                )
            )
            {
                hasAllFivePercent = true;
                break;
            }
            if (
                !hasFloorTwentyPercent
                && MatchesTargetCard(
                    effects,
                    target,
                    TargetTypeFloor,
                    TwentyPercentEffectParam,
                    requiredCategoryTargetType: TargetTypeFloor
                )
            )
            {
                hasFloorTwentyPercent = true;
            }
        }

        if (hasAllFivePercent)
            return TavernFirstCardMatchMode.AllFivePercent;
        if (hasFloorTwentyPercent)
            return TavernFirstCardMatchMode.CampaignFloorTwentyPercent;
        return TavernFirstCardMatchMode.UnmatchablePool;
    }

    public static TavernFirstCardEvaluation Evaluate(
        IReadOnlyList<TavernCardCandidate> candidates,
        TavernFirstCardTarget target
    )
        => Evaluate(
            candidates,
            target,
            target == TavernFirstCardTarget.Off
                ? TavernFirstCardMatchMode.Off
                : TavernFirstCardMatchMode.AllFivePercent
        );

    public static TavernFirstCardEvaluation Evaluate(
        IReadOnlyList<TavernCardCandidate> candidates,
        TavernFirstCardTarget target,
        TavernFirstCardMatchMode matchMode
    )
    {
        if (
            target == TavernFirstCardTarget.Off
            || matchMode == TavernFirstCardMatchMode.Off
            || matchMode == TavernFirstCardMatchMode.UnmatchablePool
        )
        {
            return new TavernFirstCardEvaluation([], shouldRetry: false, matchMode);
        }

        (int requiredTargetType, int requiredEffectParam, int? requiredCategoryTargetType) = matchMode switch
        {
            TavernFirstCardMatchMode.AllFivePercent => (
                TargetTypeAll,
                FivePercentEffectParam,
                (int?)null
            ),
            TavernFirstCardMatchMode.CampaignFloorTwentyPercent => (
                TargetTypeFloor,
                TwentyPercentEffectParam,
                (int?)TargetTypeFloor
            ),
            _ => (0, 0, (int?)null),
        };
        if (requiredTargetType == 0)
            return new TavernFirstCardEvaluation([], shouldRetry: false, matchMode);

        var matches = new List<TavernCardCandidate>();
        foreach (TavernCardCandidate candidate in candidates)
        {
            if (
                MatchesTargetCard(
                    candidate.Effects,
                    target,
                    requiredTargetType,
                    requiredEffectParam,
                    requiredCategoryTargetType
                )
            )
                matches.Add(candidate);
        }

        return new TavernFirstCardEvaluation(matches, shouldRetry: matches.Count == 0, matchMode);
    }

    private static bool MatchesTargetCard(
        IReadOnlyList<TavernCardEffect> effects,
        TavernFirstCardTarget target,
        int requiredTargetType,
        int requiredEffectParam,
        int? requiredCategoryTargetType
    )
    {
        TavernCardEffect? categoryEffect = null;
        TavernCardEffect? valueRate = null;
        foreach (TavernCardEffect effect in effects)
        {
            if (!categoryEffect.HasValue && effect.EffectType == EffectTypeAddCategory)
                categoryEffect = effect;
            if (!valueRate.HasValue && effect.EffectType == EffectTypeValueRate)
                valueRate = effect;
        }

        bool matchesCategory = categoryEffect.HasValue
            && categoryEffect.Value.EffectParam == (int)target
            && (
                !requiredCategoryTargetType.HasValue
                || categoryEffect.Value.TargetType == requiredCategoryTargetType.Value
            );
        bool matchesRate = valueRate.HasValue
            && valueRate.Value.TargetType == requiredTargetType
            && valueRate.Value.EffectParam == requiredEffectParam;
        return matchesCategory && matchesRate;
    }
}
