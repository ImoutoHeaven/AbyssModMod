#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace AbyssMod.Patches;

/// <summary>安装计划的一条：补丁类、安装条件、以及条件不满足时的原因。</summary>
public readonly struct PatchInstallEntry
{
    public PatchInstallEntry(Type patchClass, Func<bool>? condition, string deferredReason)
    {
        PatchClass = patchClass;
        Condition = condition;
        DeferredReason = deferredReason;
    }

    public Type PatchClass { get; }
    public Func<bool>? Condition { get; }
    public string DeferredReason { get; }

    public string Label => PatchRegistrationPolicy.Label(PatchClass);

    /// <summary>条件为空的条目无条件安装；有条件且不满足时只延期并记录原因。</summary>
    public bool IsEnabled => Condition == null || Condition();
}

/// <summary>
/// 补丁安装计划的唯一来源：启动前校验的清单与运行时的安装循环都从这里派生，
/// 因此不存在“被校验但从未安装”的条目。新增补丁类必须登记在此，
/// 否则 <see cref="PatchRegistrationPolicy"/> 会在启动前校验中失败。
/// </summary>
public static class PatchInstallPlan
{
    public static IReadOnlyList<PatchInstallEntry> Entries { get; } = Build();

    public static IReadOnlyList<Type> PatchClasses { get; } =
        Entries.Select(entry => entry.PatchClass).ToArray();

    private static IReadOnlyList<PatchInstallEntry> Build()
    {
        var entries = new List<PatchInstallEntry>
        {
            Always(typeof(EnhancePatch)),
            Conditional(
                typeof(ImageReplacementPatch),
                () => Plugin.Images?.Enabled == true,
                "image-replacement-disabled"
            ),
            Always(typeof(TranslationPatch)),
            Always(typeof(ItemPatch)),
            Always(typeof(BattleSessionAutoSLPatch)),
            Always(typeof(TavernFirstCardAutoSLPatch)),
            Always(typeof(BattleSettlementPayloadProbePatch)),
            Always(typeof(BattleSettlementClearResponseProbePatch)),
            Conditional(
                typeof(QuestPreviewEquipmentCallback0Patch),
                () => UsesCallbackIndex(0),
                "callback-index-unused"
            ),
            Conditional(
                typeof(QuestPreviewEquipmentCallback1Patch),
                () => UsesCallbackIndex(1),
                "callback-index-unused"
            ),
            Conditional(
                typeof(QuestPreviewEquipmentCallback2Patch),
                () => UsesCallbackIndex(2),
                "callback-index-unused"
            ),
            Always(typeof(IdleExplorationQuestPreviewEquipmentDirectPatch)),
            Always(typeof(EventQuestPreviewContextPatch)),
            Always(typeof(QuestPreviewEquipmentDropPopupPatch)),
            Always(typeof(GeneralTextPatch)),
            Always(typeof(MasterDataTranslationPatch)),
#if DEBUG
            Always(typeof(DebugPatch)),
#endif
        };

        return entries;
    }

    private static bool UsesCallbackIndex(int index) =>
        Services.QuestPreviewHarmonyPatchPlan.ActionParameterIndices.Contains(index);

    private static PatchInstallEntry Always(Type patchClass) =>
        new(patchClass, null, string.Empty);

    private static PatchInstallEntry Conditional(
        Type patchClass,
        Func<bool> condition,
        string deferredReason
    ) => new(patchClass, condition, deferredReason);
}
