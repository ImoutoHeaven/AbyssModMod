#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace AbyssMod.Patches;

/// <summary>
/// 清单与安装的唯一来源校验：安装计划里的每个补丁类都必须被程序集扫描看到，
/// 程序集里扫描到的每个补丁类也都必须在安装计划里。任何一侧多出条目都会在
/// 启动前校验中失败，因此“被校验但从未安装”不可能悄悄发生。
/// 比较使用 Type.FullName，同名但不同命名空间的补丁类不会互相掩盖。
/// 纯逻辑，只依赖 System.Reflection，可直接编入测试项目验证。
/// </summary>
public static class PatchRegistrationPolicy
{
    public const string UnregisteredPatchClass = "unregistered-patch-class";
    public const string UnknownPlanEntry = "unknown-plan-entry";
    public const string DuplicatePlanEntry = "duplicate-plan-entry";

    /// <summary>日志用的短标签；嵌套类型用 + 连接，与 Harmony 一致。</summary>
    public static string Label(Type patchClass) =>
        patchClass.DeclaringType == null
            ? patchClass.Name
            : patchClass.DeclaringType.Name + "+" + patchClass.Name;

    /// <summary>比对用的稳定键：命名空间限定的全名。</summary>
    public static string Key(Type patchClass) => patchClass.FullName ?? Label(patchClass);

    public static List<string> Validate(
        IEnumerable<string> scannedKeys,
        IEnumerable<string> planKeys
    )
    {
        var failures = new List<string>();
        var scanned = new HashSet<string>(scannedKeys, StringComparer.Ordinal);
        var planned = new List<string>(planKeys);
        var plannedSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (string key in planned)
        {
            if (!plannedSet.Add(key))
                failures.Add(DuplicatePlanEntry + ":" + key);
        }

        foreach (string key in scanned.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (!plannedSet.Contains(key))
                failures.Add(UnregisteredPatchClass + ":" + key);
        }

        foreach (string key in planned)
        {
            if (!scanned.Contains(key))
                failures.Add(UnknownPlanEntry + ":" + key);
        }

        return failures;
    }
}
