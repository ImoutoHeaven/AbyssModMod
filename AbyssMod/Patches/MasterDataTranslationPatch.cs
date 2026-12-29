using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using Absf.Master;
using AbyssMod.Services;
using HarmonyLib;
using Project.Master;

namespace AbyssMod.Patches;

/// <summary>
/// 在 MasterData 单表写入缓存后立即替换静态文本（Tier 3）。
/// 若静态包尚未就绪，则写入并发队列并由主线程 Hotkey.Update() 调用 DrainPending() 排空。
/// </summary>
[HarmonyPatch]
public static class MasterDataTranslationPatch
{
    private const string DownloadCallbackPrefix = "_DownloadFirstAsync_b__";

    private static readonly ConcurrentDictionary<
        string,
        (Il2CppSystem.Type ElementType, IMasterLoadResult Result)
    > Pending = new(StringComparer.Ordinal);

    [HarmonyTargetMethod]
    private static MethodBase TargetMethod()
    {
        Type[] parameterTypes =
        {
            typeof(Il2CppSystem.Type),
            typeof(Il2CppSystem.Object),
            typeof(bool),
        };
        var method = AccessTools
            .GetDeclaredMethods(typeof(MasterDataStore))
            .SingleOrDefault(candidate =>
                candidate.Name.StartsWith(DownloadCallbackPrefix, StringComparison.Ordinal)
                && candidate.ReturnType == typeof(void)
                && candidate
                    .GetParameters()
                    .Select(parameter => parameter.ParameterType)
                    .SequenceEqual(parameterTypes)
            );

        return method
            ?? throw new MissingMethodException(
                typeof(MasterDataStore).FullName,
                $"{DownloadCallbackPrefix}*(Type, Object, Boolean)"
            );
    }

    [HarmonyPostfix]
    public static void TranslateCachedTable(
        MasterDataStore __instance,
        Il2CppSystem.Type elementType
    )
    {
        if (!Config.Translation.Value || __instance == null || elementType == null)
            return;

        try
        {
            var trans = TranslationManager.Current;
            if (trans != null && trans.MasterDataTranslationReady)
            {
                if (!trans.HasMasterDataTranslation(elementType))
                    return;

                var result = __instance._caches[elementType];
                Translate(trans, elementType, result);
                return;
            }

            if (trans == null || !trans.StaticLoadCompleted)
            {
                var result = __instance._caches[elementType];
                if (result != null)
                    Pending[elementType.Name] = (elementType, result);
            }
        }
        catch (Exception e)
        {
            Logger.Error($"[MasterDataTranslation] failed [{elementType?.Name}]: {e}");
        }
    }

    public static void DrainPending()
    {
        if (Pending.IsEmpty)
            return;

        var trans = TranslationManager.Current;
        if (trans == null)
            return;

        if (trans.MasterDataTranslationReady)
        {
            foreach (string key in Pending.Keys)
            {
                if (Pending.TryRemove(key, out var entry))
                    Translate(trans, entry.ElementType, entry.Result);
            }
            return;
        }

        if (trans.StaticLoadCompleted)
        {
            Pending.Clear();
        }
    }

    public static void Reset()
    {
        Pending.Clear();
    }

    private static void Translate(
        TranslationManager trans,
        Il2CppSystem.Type type,
        IMasterLoadResult result
    )
    {
        if (type == null || result == null)
            return;

        if (!trans.TryTranslateMasterDataCache(type, result, out int translatedEntries))
            return;

        if (translatedEntries > 0)
            Logger.Info($"[MDT] Translated {type.Name}: {translatedEntries} entries");
    }
}
