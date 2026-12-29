using System;
using System.Collections.Generic;
using System.Reflection;
using AbyssMod.Services;
using HarmonyLib;
using Project.Api;
using Project.Ingame.Disaster;
using Project.Ingame.Exploration;

namespace AbyssMod.Patches;

/// <summary>
/// Logs the exact stage_results object generated for battle settlement. This
/// is the client-side payload fragment that contains the authoritative drop SID list.
/// 目标来自启动前校验解析出的结算目录（<see cref="StageResultsPatchTargets"/>）：
/// 共同基类本体加上每个自行声明 CreateStageResults 的子类。
/// </summary>
[HarmonyPatch]
public static class BattleSettlementPayloadProbePatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        StageResultsPatchTargets.GetCachedTargets();

    /// <summary>
    /// 单一共享后缀：按运行时结果类型分派，覆盖家族内的全部结算记录。
    /// 是否允许改写结算结果由声明类型决定，未登记的类型只记录日志。
    /// </summary>
    [HarmonyPostfix]
    private static void StageResultsPostfix(MethodBase __originalMethod, object __result)
    {
        if (!Config.BattleSessionAutoSL.Value && !Config.BattleSessionProbe.Value)
            return;

        bool allowCompletion = StageResultsPatchTargets.AllowsDropCompletion(
            __originalMethod?.DeclaringType?.FullName
        );

        switch (__result)
        {
            case ExplorationStageResults exploration:
                // 只有会补全的探索类结算才需要报出“只读”；disaster 本来就不补全。
                if (!allowCompletion && Config.BattleSessionAutoSL.Value)
                {
                    Logger.Info(
                        "[F11][SettlementProbe][DropCompletion] outcome=skipped-read-only, "
                            + $"declaringType={Describe(__originalMethod)}"
                    );
                }

                BattleSettlementPayloadTrace.CompleteAndLogExplorationStageResults(
                    exploration,
                    allowCompletion
                );
                return;
            case DisasterStageResults disaster:
                BattleSettlementPayloadTrace.LogDisasterStageResults(disaster);
                return;
            case null:
                break;
            default:
                Logger.Warn(
                    "[F11][SettlementProbe][Unhandled] outcome=unsupported-result-type "
                        + $"declaringType={Describe(__originalMethod)}, "
                        + $"resultType={__result.GetType().FullName}"
                );
                return;
        }

        // 结果为空时按声明类型保留原有的 null 告警契约。
        if (IsDisasterRecord(__originalMethod))
            BattleSettlementPayloadTrace.LogDisasterStageResults(null);
        else
            BattleSettlementPayloadTrace.CompleteAndLogExplorationStageResults(null, false);
    }

    private static bool IsDisasterRecord(MethodBase originalMethod)
    {
        Type declaringType = originalMethod?.DeclaringType;
        return declaringType != null && typeof(DisasterBattleEndRecord).IsAssignableFrom(declaringType);
    }

    private static string Describe(MethodBase method) =>
        method?.DeclaringType?.FullName + "." + method?.Name;
}
