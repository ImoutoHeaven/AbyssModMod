#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace AbyssMod.Patches;

/// <summary>
/// 结算记录家族的运行时目录：以共同基类为根，收集每个自行声明
/// <c>CreateStageResults</c> 的类型（基类本体 + 每个重写该方法的子类）。
/// 纯反射逻辑，不引用 Harmony / BepInEx / 游戏程序集，可直接编入测试项目验证。
/// </summary>
public static class StageResultsPatchTargets
{
    public const string MethodName = "CreateStageResults";

    /// <summary>
    /// 全部战斗结算记录类型的共同基类。子类必须引用根类型所在的程序集才能继承它，
    /// 因此扫描“根类型程序集 + 引用该程序集的程序集”即可覆盖整个家族。
    /// </summary>
    public const string RootTypeName = "Project.BattleResult.Top.BattleClearRecordBase";

    /// <summary>
    /// 当前构建中自行声明 <c>CreateStageResults</c> 的类型。任一类型改名、移除或脱离
    /// 家族都会在启动前校验中失败，而不是静默丢失覆盖。
    /// </summary>
    public static readonly IReadOnlyList<string> PinnedDeclaringTypes = new[]
    {
        "Project.Ingame.Exploration.ExplorationBattleEndRecord",
        "Project.Ingame.Exploration.MiningEventBattleEndRecord",
        "Project.Ingame.Disaster.DisasterBattleEndRecord",
    };

    /// <summary>
    /// 允许改写结算结果的声明类型。只登记 mode 语义已验证的那一类；其余记录（含
    /// mining event 这类子类，以及将来新增的子类）在结算路径上只读。
    /// </summary>
    public static readonly IReadOnlyList<string> CompletionDeclaringTypes = new[]
    {
        "Project.Ingame.Exploration.ExplorationBattleEndRecord",
    };

    /// <summary>
    /// 共享后缀能够分派的结算结果类型。目录里出现其它结果类型会作为校验失败处理，
    /// 而不是让覆盖悄悄缺口。
    /// </summary>
    public static readonly IReadOnlyList<string> HandledResultTypes = new[]
    {
        "Project.Api.ExplorationStageResults",
        "Project.Api.DisasterStageResults",
    };

    public const string AmbiguousTarget = "ambiguous-target";
    public const string AbstractTarget = "abstract-target";
    public const string MissingHierarchy = "missing-hierarchy";
    public const string EmptyTargetSet = "empty-target-set";
    public const string UnhandledResultType = "unhandled-result-type";

    private static readonly object CachedTargetsLock = new();
    private static IReadOnlyList<MethodBase>? _cachedTargets;

    /// <summary>
    /// 缓存启动前校验解析出的结算目标，供动态补丁 TargetMethods 读取，
    /// 避免补丁类反向依赖 PatchManager。
    /// </summary>
    public static void SetCachedTargets(IReadOnlyList<MethodBase> targets)
    {
        if (targets == null)
            throw new ArgumentNullException(nameof(targets));

        lock (CachedTargetsLock)
        {
            _cachedTargets = targets.ToArray();
        }
    }

    /// <summary>返回缓存的结算目标；若尚未执行启动前校验则抛出异常。</summary>
    public static IReadOnlyList<MethodBase> GetCachedTargets()
    {
        lock (CachedTargetsLock)
        {
            if (_cachedTargets == null)
            {
                throw new InvalidOperationException(
                    "[F11][SettlementProbe][Target] outcome=missing-preflight"
                );
            }

            return _cachedTargets;
        }
    }

    /// <summary>清空缓存的结算目标。</summary>
    public static void ResetCachedTargets()
    {
        lock (CachedTargetsLock)
        {
            _cachedTargets = null;
        }
    }

    /// <summary>
    /// 结算路径是否可以改写 drop_items。默认只读：未登记的类型一律只记录日志。
    /// </summary>
    public static bool AllowsDropCompletion(string? declaringTypeFullName) =>
        declaringTypeFullName != null
        && CompletionDeclaringTypes.Contains(declaringTypeFullName, StringComparer.Ordinal);

    /// <summary>一次目录解析的产物：目标方法、失败项、以及用于日志的声明类型清单。</summary>
    public sealed class Resolution
    {
        internal Resolution(
            IReadOnlyList<MethodInfo> targets,
            IReadOnlyList<string> failures,
            IReadOnlyList<string> declaringTypes,
            IReadOnlyList<string> pinnedDeclaringTypes,
            IReadOnlyList<string> handledResultTypes,
            IReadOnlyList<string> scannedAssemblyNames
        )
        {
            Targets = targets;
            Failures = failures;
            DeclaringTypes = declaringTypes;
            ScannedAssemblyNames = scannedAssemblyNames;
            UnpinnedDeclaringTypes = declaringTypes
                .Where(type => !pinnedDeclaringTypes.Contains(type, StringComparer.Ordinal))
                .ToArray();
            UnhandledResultTypes = targets
                .Select(target => target.ReturnType.FullName ?? target.ReturnType.Name)
                .Where(type => !handledResultTypes.Contains(type, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        public IReadOnlyList<MethodInfo> Targets { get; }
        public IReadOnlyList<string> Failures { get; }
        public IReadOnlyList<string> DeclaringTypes { get; }
        public IReadOnlyList<string> UnpinnedDeclaringTypes { get; }
        public IReadOnlyList<string> UnhandledResultTypes { get; }

        /// <summary>解析时实际扫描的程序集；安装时用它确认目录没有过期。</summary>
        public IReadOnlyList<string> ScannedAssemblyNames { get; }

        public bool Ok => Failures.Count == 0;
    }

    public static Resolution Resolve(IEnumerable<Assembly> searchAssemblies) =>
        Resolve(searchAssemblies, RootTypeName, PinnedDeclaringTypes, HandledResultTypes);

    /// <summary>
    /// 解析全部结算实现：根类型必须存在，家族内每个声明了目标方法的类型都要被收集，
    /// 固定清单里的每个类型都必须仍然自行声明该方法，每个结果类型都必须可分派。
    /// </summary>
    public static Resolution Resolve(
        IEnumerable<Assembly> searchAssemblies,
        string rootTypeName,
        IReadOnlyList<string> pinnedDeclaringTypes,
        IReadOnlyList<string> handledResultTypes
    )
    {
        Assembly[] assemblies = Normalize(searchAssemblies);

        var failures = new List<string>();
        var targets = new List<MethodInfo>();
        var declaringTypes = new List<string>();

        Type? root = PatchPreflightPolicy.FindType(assemblies, rootTypeName);
        if (root == null)
        {
            failures.Add(PatchPreflightPolicy.MissingType + ":" + rootTypeName);
            return new Resolution(
                targets,
                failures,
                declaringTypes,
                pinnedDeclaringTypes,
                handledResultTypes,
                Array.Empty<string>()
            );
        }

        Assembly[] scope = ScanScope(assemblies, root);
        foreach (Type type in TypesAssignableTo(scope, root).OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            MethodInfo[] declared = type
                .GetMethods(
                    BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
                .Where(method => method.Name == MethodName)
                .ToArray();
            if (declared.Length == 0)
                continue;

            if (declared.Length > 1)
            {
                failures.Add(
                    AmbiguousTarget + ":" + type.FullName + ":candidates=" + declared.Length
                );
                continue;
            }

            if (declared[0].IsAbstract)
            {
                failures.Add(AbstractTarget + ":" + type.FullName + "::" + MethodName);
                continue;
            }

            declaringTypes.Add(type.FullName ?? type.Name);
            targets.Add(declared[0]);
        }

        foreach (string pinned in pinnedDeclaringTypes)
        {
            Type? type = PatchPreflightPolicy.FindType(assemblies, pinned);
            if (type == null)
            {
                failures.Add(PatchPreflightPolicy.MissingType + ":" + pinned);
                continue;
            }

            if (!root.IsAssignableFrom(type))
            {
                failures.Add(MissingHierarchy + ":" + pinned + ":root=" + rootTypeName);
                continue;
            }

            bool stillDeclares = type
                .GetMethods(
                    BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
                .Any(method => method.Name == MethodName);
            if (!stillDeclares)
                failures.Add(PatchPreflightPolicy.MissingMethod + ":" + pinned + "::" + MethodName);
        }

        if (targets.Count == 0)
            failures.Add(EmptyTargetSet + ":" + rootTypeName);

        string[] unhandled = UnhandledResultTypes(targets, handledResultTypes);
        foreach (string resultType in unhandled)
            failures.Add(UnhandledResultType + ":" + resultType);

        return new Resolution(
            targets,
            failures,
            declaringTypes,
            pinnedDeclaringTypes,
            handledResultTypes,
            scope.Select(Name).OrderBy(name => name, StringComparer.Ordinal).ToArray()
        );
    }

    /// <summary>
    /// 目录的扫描范围（根类型程序集 + 引用它的程序集）。只读程序集元数据、不读类型表，
    /// 因此可在安装时低成本比对，确认启动前校验看到的目录没有过期。
    /// </summary>
    public static IReadOnlyList<string> ScanScope(
        IEnumerable<Assembly> searchAssemblies,
        string rootTypeName
    )
    {
        Assembly[] assemblies = Normalize(searchAssemblies);
        Type? root = PatchPreflightPolicy.FindType(assemblies, rootTypeName);
        if (root == null)
            return Array.Empty<string>();

        return ScanScope(assemblies, root)
            .Select(Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static Assembly[] ScanScope(IReadOnlyList<Assembly> assemblies, Type root)
    {
        string rootAssemblyName = root.Assembly.GetName().Name ?? string.Empty;
        return assemblies
            .Where(assembly =>
                !assembly.IsDynamic && CanContainSubtype(assembly, root, rootAssemblyName)
            )
            .ToArray();
    }

    private static string[] UnhandledResultTypes(
        IReadOnlyList<MethodInfo> targets,
        IReadOnlyList<string> handledResultTypes
    ) =>
        targets
            .Select(target => target.ReturnType.FullName ?? target.ReturnType.Name)
            .Where(type => !handledResultTypes.Contains(type, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static Assembly[] Normalize(IEnumerable<Assembly> searchAssemblies) =>
        (searchAssemblies ?? Array.Empty<Assembly>())
            .Where(assembly => assembly != null)
            .Distinct()
            .ToArray();

    private static string Name(Assembly assembly) => assembly.GetName().Name ?? string.Empty;

    private static IEnumerable<Type> TypesAssignableTo(IEnumerable<Assembly> assemblies, Type root)
    {
        foreach (Assembly assembly in assemblies)
        {
            foreach (Type type in SafeTypes(assembly))
            {
                if (root.IsAssignableFrom(type))
                    yield return type;
            }
        }
    }

    /// <summary>子类型必然引用根类型所在程序集；据此跳过无关程序集，避免全量扫描。</summary>
    private static bool CanContainSubtype(Assembly assembly, Type root, string rootAssemblyName)
    {
        if (assembly == root.Assembly)
            return true;

        try
        {
            return assembly
                .GetReferencedAssemblies()
                .Any(reference => reference.Name == rootAssemblyName);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>单个损坏或不完整的 interop 程序集不应中断整个目录解析。</summary>
    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            return exception.Types.Where(type => type != null).Select(type => type!);
        }
        catch (Exception)
        {
            return Array.Empty<Type>();
        }
    }
}
