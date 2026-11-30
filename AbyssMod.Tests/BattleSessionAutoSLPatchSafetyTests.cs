using System;
using System.IO;
using Xunit;

namespace AbyssMod.Tests;

/// <summary>
/// Guards the Windows x64 IL2CPP/Harmony ABI boundary for StartQuestAsync(CancellationToken).
/// Harmony's Il2CppDetourMethodPatcher misboxes inline 8-byte CancellationToken arguments on
/// 64-bit Windows, so BattleSessionAutoSLPatch must install native ABI detours instead.
/// </summary>
public sealed class BattleSessionAutoSLPatchSafetyTests
{
    [Fact]
    public void BattleSessionAutoSLPatch_uses_native_ABI_detours_instead_of_Harmony()
    {
        string root = FindRepositoryRoot();
        string patch = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "BattleSessionAutoSLPatch.cs")
        );
        string plan = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "PatchInstallPlan.cs")
        );
        string inventory = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "PatchInventory.cs")
        );
        string manager = File.ReadAllText(
            Path.Combine(root, "AbyssMod", "Patches", "PatchManager.cs")
        );

        Assert.DoesNotContain("[HarmonyPatch", patch);
        Assert.DoesNotContain("[HarmonyPostfix", patch);
        Assert.Contains("INativeDetour.CreateAndApply(", patch);
        Assert.Contains("IL2CPP.il2cpp_value_box(_ctClassPtr, (IntPtr)(&rawToken))", patch);
        Assert.Contains("ExpectedCancellationTokenSize = 8", patch);
        Assert.Contains("ExpectedUniTaskResultSize = 24", patch);
        Assert.DoesNotContain("typeof(BattleSessionAutoSLPatch)", plan);
        Assert.Contains("BattleSessionAutoSLPatch.TargetSpecs", inventory);
        Assert.Contains("BattleSessionAutoSLPatch.Prepare()", manager);
        Assert.Contains("BattleSessionAutoSLPatch.Install(", manager);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AbyssMod.Tests", "AbyssMod.Tests.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
