using System;
using System.Linq;
using System.Reflection;
using AbyssMod.Patches;
using Xunit;

namespace AbyssMod.Tests;

/// <summary>
/// 结算记录目录解析的纯逻辑测试：根类型 + 每个自行声明 CreateStageResults 的子类，
/// 固定清单里的类型改名、移除或脱离家族都必须报错，后来新增的子类必须自动纳入，
/// 不可分派的结果类型必须让校验失败，未登记类型在结算路径上必须只读。
/// </summary>
public class StageResultsPatchTargetsTests
{
    private static readonly Assembly[] SearchAssemblies = { typeof(StageResultsPatchTargetsTests).Assembly };

    private static readonly string[] HandledResultTypes = { typeof(object).FullName! };

    private static StageResultsPatchTargets.Resolution Resolve(
        string rootTypeName,
        params string[] pinnedDeclaringTypes
    ) =>
        StageResultsPatchTargets.Resolve(
            SearchAssemblies,
            rootTypeName,
            pinnedDeclaringTypes,
            HandledResultTypes
        );

    private static string Name(Type type) => type.FullName!;

    [Fact]
    public void Resolve_yields_the_root_plus_every_type_that_declares_the_method()
    {
        var resolution = Resolve(
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordAlpha)),
            Name(typeof(FakeRecordBeta)),
            Name(typeof(FakeRecordLate))
        );

        Assert.True(resolution.Ok);
        Assert.Equal(4, resolution.Targets.Count);
        Assert.Contains(Name(typeof(FakeRecordRoot)), resolution.DeclaringTypes);
        Assert.Contains(Name(typeof(FakeRecordAlpha)), resolution.DeclaringTypes);
        Assert.Contains(Name(typeof(FakeRecordBeta)), resolution.DeclaringTypes);
        Assert.Empty(resolution.UnpinnedDeclaringTypes);
        Assert.All(
            resolution.Targets,
            target => Assert.Equal(StageResultsPatchTargets.MethodName, target.Name)
        );
    }

    [Fact]
    public void Resolve_picks_up_a_subtype_that_appears_without_being_pinned()
    {
        var resolution = Resolve(
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordAlpha)),
            Name(typeof(FakeRecordBeta))
        );

        Assert.True(resolution.Ok);
        Assert.Equal(4, resolution.Targets.Count);
        Assert.Contains(Name(typeof(FakeRecordLate)), resolution.DeclaringTypes);
        Assert.Equal(new[] { Name(typeof(FakeRecordLate)) }, resolution.UnpinnedDeclaringTypes);
        Assert.Contains(
            resolution.Targets,
            target => target.DeclaringType == typeof(FakeRecordLate)
        );
    }

    [Fact]
    public void Resolve_reports_a_pinned_type_that_no_longer_declares_the_method()
    {
        var resolution = Resolve(
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordInheriting))
        );

        Assert.False(resolution.Ok);
        Assert.Contains(
            "missing-method:"
                + Name(typeof(FakeRecordInheriting))
                + "::"
                + StageResultsPatchTargets.MethodName,
            resolution.Failures
        );
    }

    [Fact]
    public void Resolve_reports_a_pinned_type_that_disappeared()
    {
        var resolution = Resolve(Name(typeof(FakeRecordRoot)), "No.Such.BattleEndRecord");

        Assert.False(resolution.Ok);
        Assert.Contains("missing-type:No.Such.BattleEndRecord", resolution.Failures);
    }

    [Fact]
    public void Resolve_reports_a_pinned_type_that_left_the_hierarchy()
    {
        var resolution = Resolve(
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeRecordRoot)),
            Name(typeof(FakeUnrelatedRecord))
        );

        Assert.False(resolution.Ok);
        Assert.Contains(
            "missing-hierarchy:"
                + Name(typeof(FakeUnrelatedRecord))
                + ":root="
                + Name(typeof(FakeRecordRoot)),
            resolution.Failures
        );
    }

    [Fact]
    public void Resolve_fails_closed_when_the_root_type_is_missing()
    {
        var resolution = Resolve("No.Such.RecordBase", "No.Such.RecordBase");

        Assert.False(resolution.Ok);
        Assert.Contains("missing-type:No.Such.RecordBase", resolution.Failures);
        Assert.Empty(resolution.Targets);
    }

    [Fact]
    public void Resolve_reports_an_abstract_declaration()
    {
        var resolution = Resolve(
            Name(typeof(FakeAbstractRoot)),
            Name(typeof(FakeAbstractRoot))
        );

        Assert.False(resolution.Ok);
        Assert.Contains(
            "abstract-target:"
                + Name(typeof(FakeAbstractRoot))
                + "::"
                + StageResultsPatchTargets.MethodName,
            resolution.Failures
        );
    }

    [Fact]
    public void Resolve_fails_when_a_result_type_cannot_be_dispatched()
    {
        var resolution = StageResultsPatchTargets.Resolve(
            SearchAssemblies,
            Name(typeof(FakeRecordRoot)),
            new[] { Name(typeof(FakeRecordRoot)) },
            Array.Empty<string>()
        );

        Assert.False(resolution.Ok);
        Assert.Contains("unhandled-result-type:" + typeof(object).FullName!, resolution.Failures);
    }

    [Fact]
    public void Resolve_records_the_scanned_assembly_scope()
    {
        var resolution = Resolve(Name(typeof(FakeRecordRoot)), Name(typeof(FakeRecordRoot)));

        Assert.Contains(
            typeof(StageResultsPatchTargetsTests).Assembly.GetName().Name!,
            resolution.ScannedAssemblyNames
        );
        Assert.Equal(
            StageResultsPatchTargets.ScanScope(SearchAssemblies, Name(typeof(FakeRecordRoot))),
            resolution.ScannedAssemblyNames
        );
    }

    [Fact]
    public void AllowsDropCompletion_is_opt_in_per_declaring_type()
    {
        Assert.True(
            StageResultsPatchTargets.AllowsDropCompletion(
                "Project.Ingame.Exploration.ExplorationBattleEndRecord"
            )
        );
        Assert.False(
            StageResultsPatchTargets.AllowsDropCompletion(
                "Project.Ingame.Exploration.MiningEventBattleEndRecord"
            )
        );
        Assert.False(
            StageResultsPatchTargets.AllowsDropCompletion(
                "Project.Ingame.Disaster.DisasterBattleEndRecord"
            )
        );
        Assert.False(StageResultsPatchTargets.AllowsDropCompletion(null));
        Assert.False(StageResultsPatchTargets.AllowsDropCompletion("Some.Future.BattleEndRecord"));
    }

    [Fact]
    public void Shipped_pins_are_non_empty_and_unique()
    {
        Assert.NotEmpty(StageResultsPatchTargets.PinnedDeclaringTypes);
        Assert.Equal(
            StageResultsPatchTargets.PinnedDeclaringTypes.Count,
            StageResultsPatchTargets.PinnedDeclaringTypes.Distinct().Count()
        );
        Assert.Contains(
            "Project.Ingame.Exploration.MiningEventBattleEndRecord",
            StageResultsPatchTargets.PinnedDeclaringTypes
        );
        Assert.All(
            StageResultsPatchTargets.CompletionDeclaringTypes,
            type => Assert.Contains(type, StageResultsPatchTargets.PinnedDeclaringTypes)
        );
    }

    private class FakeRecordRoot
    {
        public virtual object CreateStageResults() => new();
    }

    private class FakeRecordAlpha : FakeRecordRoot
    {
        public override object CreateStageResults() => new();
    }

    private class FakeRecordBeta : FakeRecordRoot
    {
        public override object CreateStageResults() => new();
    }

    /// <summary>故意不列入固定清单：模拟后来新增的结算记录子类。</summary>
    private class FakeRecordLate : FakeRecordRoot
    {
        public override object CreateStageResults() => new();
    }

    /// <summary>继承但不重写：没有自己的实现，不需要被挂载。</summary>
    private class FakeRecordInheriting : FakeRecordRoot { }

    private class FakeUnrelatedRecord
    {
        public object CreateStageResults() => new();
    }

    private abstract class FakeAbstractRoot
    {
        public abstract object CreateStageResults();
    }
}
