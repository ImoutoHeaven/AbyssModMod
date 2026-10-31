using AbyssMod.Services;
using HarmonyLib;
using Project.Api;
using Project.BattleResult;

namespace AbyssMod.Patches;

/// <summary>
/// Logs the finish-quest response that closes a battle session, so the accepted
/// settlement payload can be correlated with the server-side drop list.
/// 该站点与结算 payload 后缀分属两个补丁类：后缀类使用 TargetMethods 做目录解析，
/// Harmony 会把类内全部补丁方法套用到每个目标上，混在同一个类里会让该前缀
/// 也被挂到每个 CreateStageResults 上。
/// </summary>
[HarmonyPatch]
public static class BattleSettlementClearResponseProbePatch
{
    [HarmonyPrefix]
    [HarmonyPatch(typeof(BattleResultUtility), nameof(BattleResultUtility.CreateBattleResultModel))]
    private static void ResultModelPrefix(IFinishQuestResponseEntity entity)
    {
        if (!Config.BattleSessionAutoSL.Value && !Config.BattleSessionProbe.Value)
            return;

        BattleSettlementPayloadTrace.LogFinishResponse(entity);
    }
}
