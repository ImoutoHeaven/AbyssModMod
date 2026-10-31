using AbyssMod.Patches;
using Xunit;

namespace AbyssMod.Tests;

/// <summary>
/// 清单与安装的唯一来源规则：程序集扫描到的补丁类集合必须与安装计划完全一致。
/// “被校验但从未安装”（扫描有、计划无）与“计划有、代码无”都必须报错，
/// 且同名但不同命名空间的补丁类不能互相掩盖。
/// </summary>
public class PatchRegistrationPolicyTests
{
    [Fact]
    public void Validate_accepts_a_plan_that_matches_the_scan()
    {
        var failures = PatchRegistrationPolicy.Validate(
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.BetaPatch" },
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.BetaPatch" }
        );

        Assert.Empty(failures);
    }

    [Fact]
    public void Validate_flags_a_scanned_patch_class_missing_from_the_plan()
    {
        var failures = PatchRegistrationPolicy.Validate(
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.OrphanProbePatch" },
            new[] { "AbyssMod.Patches.AlphaPatch" }
        );

        Assert.Equal(
            new[] { "unregistered-patch-class:AbyssMod.Patches.OrphanProbePatch" },
            failures
        );
    }

    [Fact]
    public void Validate_flags_a_plan_entry_the_scan_never_sees()
    {
        var failures = PatchRegistrationPolicy.Validate(
            new[] { "AbyssMod.Patches.AlphaPatch" },
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.GhostPatch" }
        );

        Assert.Equal(new[] { "unknown-plan-entry:AbyssMod.Patches.GhostPatch" }, failures);
    }

    [Fact]
    public void Validate_flags_duplicate_plan_entries()
    {
        var failures = PatchRegistrationPolicy.Validate(
            new[] { "AbyssMod.Patches.AlphaPatch" },
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.AlphaPatch" }
        );

        Assert.Equal(new[] { "duplicate-plan-entry:AbyssMod.Patches.AlphaPatch" }, failures);
    }

    [Fact]
    public void Validate_reports_every_direction_in_one_pass()
    {
        var failures = PatchRegistrationPolicy.Validate(
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.OrphanProbePatch" },
            new[] { "AbyssMod.Patches.AlphaPatch", "AbyssMod.Patches.GhostPatch" }
        );

        Assert.Contains("unregistered-patch-class:AbyssMod.Patches.OrphanProbePatch", failures);
        Assert.Contains("unknown-plan-entry:AbyssMod.Patches.GhostPatch", failures);
        Assert.Equal(2, failures.Count);
    }

    [Fact]
    public void Validate_does_not_collapse_same_named_classes_in_different_namespaces()
    {
        var failures = PatchRegistrationPolicy.Validate(
            new[] { "AbyssMod.Patches.One.ProbePatch", "AbyssMod.Patches.Two.ProbePatch" },
            new[] { "AbyssMod.Patches.One.ProbePatch" }
        );

        Assert.Equal(
            new[] { "unregistered-patch-class:AbyssMod.Patches.Two.ProbePatch" },
            failures
        );
    }

    [Fact]
    public void Key_is_namespace_qualified_and_label_stays_readable()
    {
        Assert.Equal(
            "AbyssMod.Tests.PatchRegistrationPolicyTests+Outer",
            PatchRegistrationPolicy.Key(typeof(Outer))
        );
        Assert.Equal(
            "PatchRegistrationPolicyTests+Outer",
            PatchRegistrationPolicy.Label(typeof(Outer))
        );
        Assert.Equal(
            nameof(PatchRegistrationPolicyTests),
            PatchRegistrationPolicy.Label(typeof(PatchRegistrationPolicyTests))
        );
    }

    private class Outer { }
}
