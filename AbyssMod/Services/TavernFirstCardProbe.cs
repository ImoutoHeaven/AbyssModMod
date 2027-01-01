using System;
using System.Collections.Generic;
using System.Linq;
using Absf;
using Project.Api;
using Project.Master;
using Project.Master.NoaMessagePack;

namespace AbyssMod.Services;

internal sealed class TavernFirstCardProbeReport
{
    public IReadOnlyList<TavernCardCandidate> Candidates { get; }
    public int WorkedCount { get; }
    public int SelectedCount { get; }
    public string Error { get; }

    public TavernFirstCardProbeReport(
        IReadOnlyList<TavernCardCandidate> candidates,
        int workedCount,
        int selectedCount,
        string error = ""
    )
    {
        Candidates = candidates;
        WorkedCount = workedCount;
        SelectedCount = selectedCount;
        Error = error;
    }

    public string FormatCandidates()
    {
        if (Candidates.Count == 0)
            return "none";

        return string.Join(
            "; ",
            Candidates.Select(candidate =>
                $"sid={candidate.ServerCardId} master={candidate.MasterCardId} effects="
                + string.Join(
                    "|",
                    candidate.Effects.Select(effect =>
                        $"target={effect.TargetType},type={effect.EffectType},param={effect.EffectParam}"
                    )
                )
            )
        );
    }
}

internal static class TavernFirstCardProbe
{
    private static TavernCardEffectCatalog _catalog;
    private static TavernCardPoolCatalog _poolCatalog;

    public static TavernFirstCardProbeReport Parse(TavernExecWorkResponseEntity response)
    {
        if (response == null)
            return Error("missing-exec-work-response");
        if (response.tavern_daily_card == null)
            return Error("missing-tavern-daily-card");
        if (response.tavern_cards == null || response.tavern_cards.Length == 0)
        {
            return Error(
                "missing-tavern-cards",
                response.tavern_daily_card.worked_count,
                response.tavern_daily_card.selected_count
            );
        }
        if (!TryGetMasterCatalog(out TavernCardEffectCatalog catalog, out string error))
        {
            return Error(
                error,
                response.tavern_daily_card.worked_count,
                response.tavern_daily_card.selected_count
            );
        }

        var candidates = new List<TavernCardCandidate>(response.tavern_cards.Length);
        for (int i = 0; i < response.tavern_cards.Length; i++)
        {
            TavernCardsEntity serverCard = response.tavern_cards[i];
            if (serverCard == null)
            {
                return Error(
                    $"null-tavern-card:{i}",
                    response.tavern_daily_card.worked_count,
                    response.tavern_daily_card.selected_count
                );
            }
            if (!catalog.TryResolveCardEffects(serverCard.m_tavern_card_id, out var effects, out string cardError))
            {
                return Error(
                    cardError,
                    response.tavern_daily_card.worked_count,
                    response.tavern_daily_card.selected_count
                );
            }

            candidates.Add(
                new TavernCardCandidate(serverCard.id, serverCard.m_tavern_card_id, effects)
            );
        }

        return new TavernFirstCardProbeReport(
            candidates,
            response.tavern_daily_card.worked_count,
            response.tavern_daily_card.selected_count
        );
    }

    public static bool TryResolveMatchMode(
        long campaignId,
        TavernFirstCardTarget target,
        out TavernFirstCardMatchMode matchMode,
        out int cardSetId,
        out string error,
        IReadOnlyList<long> candidateMasterCardIds = null
    )
    {
        if (!TryGetMasterCatalog(out TavernCardEffectCatalog catalog, out error))
        {
            matchMode = TavernFirstCardMatchMode.UnmatchablePool;
            cardSetId = 0;
            return false;
        }
        if (!TryGetPoolCatalog(out TavernCardPoolCatalog poolCatalog, out error))
        {
            matchMode = TavernFirstCardMatchMode.UnmatchablePool;
            cardSetId = 0;
            return false;
        }
        if (!poolCatalog.TryResolveCardSetId(campaignId, candidateMasterCardIds, out cardSetId))
        {
            matchMode = TavernFirstCardMatchMode.UnmatchablePool;
            error = $"missing-m-tavern-campaign:{campaignId}";
            return false;
        }

        IReadOnlyList<IReadOnlyList<TavernCardEffect>> poolEffects =
            poolCatalog.GetPoolCardEffects(cardSetId, catalog);
        matchMode = TavernFirstCardAutoSLPolicy.ResolveMatchMode(poolEffects, target);
        error = string.Empty;
        return true;
    }

    private static bool TryGetMasterCatalog(
        out TavernCardEffectCatalog catalog,
        out string error
    )
    {
        if (_catalog != null)
        {
            catalog = _catalog;
            error = string.Empty;
            return true;
        }

        try
        {
            MasterDataStore store = Engine.Get<MasterDataStore>();
            MTavernCards[] cards = store?.GetCache<MTavernCards>();
            MTavernCardEffects[] effects = store?.GetCache<MTavernCardEffects>();
            if (cards == null || cards.Length == 0)
                return Missing(out catalog, out error, "missing-m-tavern-cards-cache");
            if (effects == null || effects.Length == 0)
                return Missing(out catalog, out error, "missing-m-tavern-card-effects-cache");

            var effectsById = new Dictionary<long, TavernCardEffect>();
            for (int i = 0; i < effects.Length; i++)
            {
                MTavernCardEffects row = effects[i];
                if (row == null)
                    continue;
                effectsById[row.id] = new TavernCardEffect(
                    row.target_type,
                    row.effect_type,
                    row.effect_param
                );
            }

            var cardRows = new List<TavernCardMasterRow>(cards.Length);
            for (int i = 0; i < cards.Length; i++)
            {
                MTavernCards row = cards[i];
                if (row == null)
                    continue;
                cardRows.Add(new TavernCardMasterRow(
                    row.id,
                    row.m_tavern_card_effect_id_1,
                    row.m_tavern_card_effect_id_2,
                    row.m_tavern_card_effect_id_3
                ));
            }

            TavernCardEffectCatalog built = TavernCardEffectCatalog.Build(
                cardRows,
                effectsById,
                out error
            );
            if (built == null)
            {
                catalog = null;
                return false;
            }

            _catalog = built;
            catalog = _catalog;
            error = string.Empty;
            Logger.Info(
                $"[F11][TavernAutoSL] master catalog loaded, cards={cards.Length}, "
                    + $"effects={effects.Length}, validCards={catalog.EffectsByCardId.Count}, "
                    + $"ignoredEffectCards={catalog.IgnoredEffectIdsByCardId.Count}, "
                    + $"unresolvedCards={catalog.MissingEffectByCardId.Count}"
            );
            if (catalog.IgnoredEffectIdsByCardId.Count > 0)
            {
                Logger.Warn(
                    $"[F11][TavernAutoSL] ignored unresolved optional effect ID(s) on "
                        + $"{catalog.IgnoredEffectIdsByCardId.Count} master card(s): "
                        + $"{catalog.FormatIgnoredEffectsSummary()}"
                );
            }
            if (catalog.MissingEffectByCardId.Count > 0)
            {
                Logger.Warn(
                    $"[F11][TavernAutoSL] skipped {catalog.MissingEffectByCardId.Count} "
                        + $"master card(s) with unresolved effect IDs: "
                        + $"{catalog.FormatUnresolvedSummary()}"
                );
            }
            return true;
        }
        catch (Exception ex)
        {
            catalog = null;
            error = $"tavern-master-load-error:{ex.GetType().Name}:{ex.Message}";
            return false;
        }
    }

    private static bool TryGetPoolCatalog(
        out TavernCardPoolCatalog poolCatalog,
        out string error
    )
    {
        if (_poolCatalog != null)
        {
            poolCatalog = _poolCatalog;
            error = string.Empty;
            return true;
        }

        try
        {
            MasterDataStore store = Engine.Get<MasterDataStore>();
            MTavernCampaigns[] campaigns = store?.GetCache<MTavernCampaigns>();
            MTavernCardLevels[] cardLevels = store?.GetCache<MTavernCardLevels>();
            if (cardLevels == null || cardLevels.Length == 0)
                return MissingPool(out poolCatalog, out error, "missing-m-tavern-card-levels-cache");

            var campaignRows = new List<TavernCampaignMasterRow>(campaigns?.Length ?? 0);
            if (campaigns != null)
            {
                for (int i = 0; i < campaigns.Length; i++)
                {
                    MTavernCampaigns row = campaigns[i];
                    if (row == null)
                        continue;
                    campaignRows.Add(new TavernCampaignMasterRow(row.id, row.card_set_id));
                }
            }

            var cardLevelRows = new List<TavernCardLevelMasterRow>(cardLevels.Length);
            for (int i = 0; i < cardLevels.Length; i++)
            {
                MTavernCardLevels row = cardLevels[i];
                if (row == null)
                    continue;
                cardLevelRows.Add(new TavernCardLevelMasterRow(
                    row.m_tavern_card_id,
                    row.card_set_id
                ));
            }

            TavernCardPoolCatalog built = TavernCardPoolCatalog.Build(
                campaignRows,
                cardLevelRows,
                out error
            );
            if (built == null)
            {
                poolCatalog = null;
                return false;
            }

            _poolCatalog = built;
            poolCatalog = _poolCatalog;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            poolCatalog = null;
            error = $"tavern-pool-load-error:{ex.GetType().Name}:{ex.Message}";
            return false;
        }
    }

    private static bool MissingPool(
        out TavernCardPoolCatalog poolCatalog,
        out string error,
        string detail
    )
    {
        poolCatalog = null;
        error = detail;
        return false;
    }

    private static bool Missing(
        out TavernCardEffectCatalog catalog,
        out string error,
        string detail
    )
    {
        catalog = null;
        error = detail;
        return false;
    }

    private static TavernFirstCardProbeReport Error(
        string error,
        int workedCount = 0,
        int selectedCount = 0
    ) => new(Array.Empty<TavernCardCandidate>(), workedCount, selectedCount, error);
}
