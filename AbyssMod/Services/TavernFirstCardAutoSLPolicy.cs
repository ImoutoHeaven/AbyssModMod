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

public sealed class TavernCardEffectCatalog
{
    public IReadOnlyDictionary<long, IReadOnlyList<TavernCardEffect>> EffectsByCardId { get; }
    public IReadOnlyDictionary<long, int> MissingEffectByCardId { get; }

    private TavernCardEffectCatalog(
        IReadOnlyDictionary<long, IReadOnlyList<TavernCardEffect>> effectsByCardId,
        IReadOnlyDictionary<long, int> missingEffectByCardId
    )
    {
        EffectsByCardId = effectsByCardId;
        MissingEffectByCardId = missingEffectByCardId;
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
        for (int i = 0; i < cards.Count; i++)
        {
            TavernCardMasterRow row = cards[i];
            int[] effectIds = [row.EffectId1, row.EffectId2, row.EffectId3];
            var cardEffects = new List<TavernCardEffect>(effectIds.Length);
            int? missingEffectId = null;
            foreach (int effectId in effectIds)
            {
                if (effectId == 0)
                    continue;
                if (!effectsById.TryGetValue(effectId, out TavernCardEffect effect))
                {
                    missingEffectId = effectId;
                    break;
                }
                cardEffects.Add(effect);
            }

            if (missingEffectId.HasValue)
            {
                loaded.Remove(row.Id);
                missingByCard[row.Id] = missingEffectId.Value;
            }
            else
            {
                missingByCard.Remove(row.Id);
                loaded[row.Id] = cardEffects;
            }
        }

        error = string.Empty;
        return new TavernCardEffectCatalog(loaded, missingByCard);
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
    {
        int limit = Math.Max(0, maxSamples);
        if (MissingEffectByCardId.Count == 0 || limit == 0)
            return "none";

        var samples = new List<string>(Math.Min(limit, MissingEffectByCardId.Count));
        foreach (var entry in MissingEffectByCardId)
        {
            if (samples.Count >= limit)
                break;
            samples.Add($"card={entry.Key}:effect={entry.Value}");
        }

        string suffix = MissingEffectByCardId.Count > samples.Count
            ? $", ... (+{MissingEffectByCardId.Count - samples.Count} more)"
            : string.Empty;
        return string.Join(", ", samples) + suffix;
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

    public TavernFirstCardEvaluation(
        IReadOnlyList<TavernCardCandidate> matches,
        bool shouldRetry
    )
    {
        Matches = matches;
        ShouldRetry = shouldRetry;
    }
}

public static class TavernFirstCardAutoSLPolicy
{
    private const int TargetTypeAll = 1;
    private const int EffectTypeValueRate = 10;
    private const int EffectTypeAddCategory = 20;
    private const int FivePercentEffectParam = 50;

    public static bool IsFirstCardTurn(int selectedCount) => selectedCount == 0;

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

    public static TavernFirstCardEvaluation Evaluate(
        IReadOnlyList<TavernCardCandidate> candidates,
        TavernFirstCardTarget target
    )
    {
        if (target == TavernFirstCardTarget.Off)
            return new TavernFirstCardEvaluation([], shouldRetry: false);

        var matches = new List<TavernCardCandidate>();
        foreach (TavernCardCandidate candidate in candidates)
        {
            int? category = null;
            TavernCardEffect? valueRate = null;
            foreach (TavernCardEffect effect in candidate.Effects)
            {
                if (
                    !category.HasValue
                    && effect.EffectType == EffectTypeAddCategory
                )
                    category = effect.EffectParam;
                if (!valueRate.HasValue && effect.EffectType == EffectTypeValueRate)
                    valueRate = effect;
            }

            bool matchesFivePercentAll = valueRate.HasValue
                && valueRate.Value.TargetType == TargetTypeAll
                && valueRate.Value.EffectParam == FivePercentEffectParam;
            if (category == (int)target && matchesFivePercentAll)
                matches.Add(candidate);
        }

        return new TavernFirstCardEvaluation(matches, shouldRetry: matches.Count == 0);
    }
}
