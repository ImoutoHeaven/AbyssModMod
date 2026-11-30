#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace AbyssMod.Patches;

/// <summary>
/// Harmony 补丁管理器。启动前先校验 <see cref="PatchInventory"/> 中登记的全部补丁目标，
/// 通过后才安装补丁；任何目标缺失都会逐项记录并中止加载，避免出现半安装状态。
/// </summary>
public static class PatchManager
{
    /// <summary>启动前 precheck 结果。Failures 为空时才会进入实际安装。</summary>
    public sealed class PreflightOutcome
    {
        internal PreflightOutcome(
            int classCount,
            int siteCount,
            IReadOnlyList<string> failures,
            IReadOnlyList<MethodBase> resolvedTargets
        )
        {
            ClassCount = classCount;
            SiteCount = siteCount;
            Failures = failures;
            ResolvedTargets = resolvedTargets;
        }

        public int ClassCount { get; }
        public int SiteCount { get; }
        public IReadOnlyList<string> Failures { get; }
        public IReadOnlyList<MethodBase> ResolvedTargets { get; }
        public bool Ok => Failures.Count == 0;
    }

    /// <summary>
    /// 解析全部补丁目标：注解声明的目标用声明类型 + 方法名精确解析，目录驱动的目标通过各自的
    /// TargetMethods/TargetMethod 实际执行一次，最后校验安装计划与程序集扫描是否一致。
    /// </summary>
    public static PreflightOutcome Preflight()
    {
        var specs = new List<PatchPreflightPolicy.PatchTargetSpec>(
            PatchInventory.AttributeSpecs()
        );
        specs.AddRange(PatchInventory.PinnedTargetSpecs());

        // 读取补丁属性会触发游戏 interop 程序集加载，快照必须在那之后取。
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();

        PatchPreflightPolicy.Report attributeReport = PatchPreflightPolicy.Check(specs, assemblies);

        var failures = new List<string>(attributeReport.Failures);
        failures.AddRange(
            PatchRegistrationPolicy.Validate(
                PatchInventory.ScannedPatchClassKeys(),
                PatchInstallPlan.Entries.Select(entry => PatchRegistrationPolicy.Key(entry.PatchClass))
            )
        );
        var resolved = new List<MethodBase>(attributeReport.Targets);

        // 结算目录只在这里解析一次，安装阶段直接复用；中途失败即整份校验失败。
        StageResultsPatchTargets.Resolution settlement = StageResultsPatchTargets.Resolve(assemblies);
        _settlementResolution = settlement;
        failures.AddRange(settlement.Failures);
        foreach (MethodInfo target in settlement.Targets)
        {
            if (!resolved.Contains(target))
                resolved.Add(target);
        }

        foreach (Type patchClass in PatchInventory.DynamicTargetClasses)
        {
            var dynamicTargets = new List<MethodBase?>();
            try
            {
                dynamicTargets.AddRange(RunDynamicTargetProvider(patchClass, "TargetMethods"));
                dynamicTargets.AddRange(RunDynamicTargetProvider(patchClass, "TargetMethod"));
            }
            catch (Exception exception)
            {
                failures.Add(
                    patchClass.Name + " => " + PatchPreflightPolicy.TargetError + ":"
                        + PatchPreflightPolicy.Describe(exception)
                );
                continue;
            }

            failures.AddRange(
                PatchPreflightPolicy.CheckResolvedLikeTargets(patchClass.Name, dynamicTargets)
            );

            if (dynamicTargets.Count == 0)
            {
                // 目录为空意味着补丁装不上去，与“目标缺失”同类，必须视为失败。
                failures.Add(patchClass.Name + " => " + PatchPreflightPolicy.MissingMethod + ":empty-target-set");
                continue;
            }

            foreach (MethodBase? target in dynamicTargets)
            {
                if (target != null && !resolved.Contains(target))
                    resolved.Add(target);
            }
        }

        return new PreflightOutcome(
            PatchInventory.PatchClasses.Count,
            attributeReport.SiteCount,
            failures,
            resolved
        );
    }

    private static StageResultsPatchTargets.Resolution? _settlementResolution;

    /// <summary>
    /// 启动前校验解析出的结算目标。安装时直接复用这一份，不重新枚举类型表；
    /// 若扫描范围（根类型程序集 + 引用它的程序集）已变化，说明目录可能已过期，直接失败。
    /// </summary>
    internal static IReadOnlyList<MethodBase> SettlementTargets()
    {
        StageResultsPatchTargets.Resolution? cached = _settlementResolution;
        if (cached == null)
            throw new InvalidOperationException(
                "[F11][SettlementProbe][Target] outcome=missing-preflight"
            );

        IReadOnlyList<string> scope = StageResultsPatchTargets.ScanScope(
            AppDomain.CurrentDomain.GetAssemblies(),
            StageResultsPatchTargets.RootTypeName
        );
        if (!scope.SequenceEqual(cached.ScannedAssemblyNames, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "[F11][SettlementProbe][Target] outcome=stale-resolution scope="
                    + string.Join("|", scope)
                    + " preflight="
                    + string.Join("|", cached.ScannedAssemblyNames)
            );
        }

        return cached.Targets.Cast<MethodBase>().ToArray();
    }

    /// <summary>
    /// 创建并注册所有 Harmony 补丁。只在 Preflight 通过后调用。
    /// 安装循环直接遍历 <see cref="PatchInstallPlan"/>，与启动前校验使用同一份条目。
    /// </summary>
    public static void Initialize()
    {
        // 结算目录与原生 ABI 目标的校验必须先于第一次安装，否则失败会留下半安装状态。
        SettlementTargets();
        BattleSessionAutoSLPatch.PreparedPlan battleAutoSlPlan = BattleSessionAutoSLPatch.Prepare();
        (IntPtr MethodPointer, IntPtr CtClassPtr) titleMoviePlan =
            EnhancePatch.PrepareTitleMovieDetour();
        IntPtr novelLogAddPointer = TranslationPatch.PrepareNovelLogAddDetour();

        int installed = 0;
        var deferred = new List<string>();
        foreach (PatchInstallEntry entry in PatchInstallPlan.Entries)
        {
            if (!entry.IsEnabled)
            {
                deferred.Add(entry.Label + "(" + entry.DeferredReason + ")");
                continue;
            }

            Harmony.CreateAndPatchAll(entry.PatchClass);
            installed++;
        }

        BattleSessionAutoSLPatch.Install(battleAutoSlPlan);
        EnhancePatch.InstallTitleMovieDetour(titleMoviePlan);
        TranslationPatch.InstallNovelLogAddDetour(novelLogAddPointer);

        Logger.Info(
            $"[AbyssMod install] installed={installed}, deferred={deferred.Count}"
                + (deferred.Count == 0 ? string.Empty : ", deferredClasses=" + string.Join(";", deferred))
        );
        WarnUnsupportedQuestPreviewCallbackIndices();
    }

    private static void WarnUnsupportedQuestPreviewCallbackIndices()
    {
        foreach (
            int actionParameterIndex in Services.QuestPreviewHarmonyPatchPlan.ActionParameterIndices
        )
        {
            if (actionParameterIndex >= 0 && actionParameterIndex <= 2)
                continue;

            Logger.Warn(
                $"[F6][EquipmentTarget][Binding] outcome=skipped-unsupported-callback-index "
                    + $"index={actionParameterIndex}"
            );
        }
    }

    private static IEnumerable<MethodBase?> RunDynamicTargetProvider(Type patchClass, string name)
    {
        MethodInfo? provider = patchClass.GetMethod(
            name,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
        );
        if (provider == null)
            return Array.Empty<MethodBase?>();

        object? result = provider.Invoke(null, null);
        return result switch
        {
            IEnumerable<MethodBase> sequence => sequence.Cast<MethodBase?>(),
            MethodBase single => new MethodBase?[] { single },
            _ => Array.Empty<MethodBase?>(),
        };
    }
}
