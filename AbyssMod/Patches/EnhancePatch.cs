using System;
using System.Runtime.InteropServices;
using Absf;
using AbyssMod.Services;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using Il2CppSystem.Threading;
using Project.Notice;
using Project.Novel;
using UnityEngine.Networking;

namespace AbyssMod.Patches;

/// <summary>
/// 游戏通用增强补丁：音量警告、语音中断、标题动画与网络超时保护。
/// </summary>
[HarmonyPatch]
public static class EnhancePatch
{
    private static int _allowStopVoiceCount;

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(SoundCautionPopupController),
        nameof(SoundCautionPopupController.SetupPopupEvent)
    )]
    public static bool DisableSoundCaution(SoundCautionPopupController __instance)
    {
        if (!Config.SoundCaution.Value)
        {
            __instance._onClickOk.Invoke();
            return false;
        }

        return true;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelSoundManager), nameof(NovelSoundManager.StopCategory))]
    public static bool CancelStoppingVoice(int nCategory, bool playFade)
    {
        if (Config.VoiceInterruption.Value || _allowStopVoiceCount > 0)
            return true;

        return nCategory != 2 || playFade;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelSoundManager), nameof(NovelSoundManager.PlaySound))]
    public static void StopVoiceBeforePlaying(NovelSoundManager __instance, SoundCategory category)
    {
        if (!Config.VoiceInterruption.Value && category == SoundCategory.Voice)
        {
            _allowStopVoiceCount++;
            try
            {
                __instance.StopCategory(2, false);
            }
            finally
            {
                _allowStopVoiceCount--;
            }
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(UnityWebRequest), "set_timeout", new[] { typeof(int) })]
    public static void ChangeTimeoutLimit(ref int value)
    {
        if (value > 0 && value < 60)
            value = 60;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PlayMovieDelegate(
        IntPtr instancePtr,
        IntPtr cancellationTokenSourcePtr,
        IntPtr methodInfo
    );

    private static INativeDetour _playMovieDetour;
    private static PlayMovieDelegate _playMovieCallback;
    private static PlayMovieDelegate _playMovieTrampoline;
    private static IntPtr _ctClassPtr;

    internal static PatchPreflightPolicy.PatchTargetSpec TitleMovieTargetSpec { get; } =
        new(
            nameof(EnhancePatch),
            "DisableTitleMovie#1",
            typeof(Project.Title.TopView).FullName,
            nameof(Project.Title.TopView.PlayMovie),
            new[] { typeof(CancellationToken) }
        );

    internal static (IntPtr MethodPointer, IntPtr CtClassPtr) PrepareTitleMovieDetour()
    {
        IntPtr ctClassPtr =
            NativeDetourHelper.RequireWindowsX64CancellationTokenClass("DisableTitleMovie");
        IntPtr methodPointer = NativeDetourHelper.ResolveMethodPointer(
            typeof(Project.Title.TopView),
            nameof(Project.Title.TopView.PlayMovie),
            new[] { typeof(CancellationToken) },
            typeof(void)
        );
        return (methodPointer, ctClassPtr);
    }

    internal static void InstallTitleMovieDetour((IntPtr MethodPointer, IntPtr CtClassPtr) prepared)
    {
        if (_playMovieDetour != null)
            return;

        _ctClassPtr = prepared.CtClassPtr;
        _playMovieCallback = DetourPlayMovie;
        _playMovieDetour = INativeDetour.CreateAndApply(
            prepared.MethodPointer,
            _playMovieCallback,
            out _playMovieTrampoline
        );
    }

    private static unsafe void DetourPlayMovie(
        IntPtr instancePtr,
        IntPtr cancellationTokenSourcePtr,
        IntPtr methodInfo
    )
    {
        PlayMovieDelegate trampoline = _playMovieTrampoline;
        if (trampoline == null)
            return;

        trampoline(instancePtr, cancellationTokenSourcePtr, methodInfo);

        try
        {
            if (Config.TitleMovie.Value || instancePtr == IntPtr.Zero)
                return;

            Project.Title.TopView instance =
                Il2CppObjectPool.Get<Project.Title.TopView>(instancePtr);
            if (instance == null)
                return;

            IntPtr rawToken = cancellationTokenSourcePtr;
            IntPtr boxedToken = IL2CPP.il2cpp_value_box(_ctClassPtr, (IntPtr)(&rawToken));
            if (boxedToken == IntPtr.Zero)
                return;

            instance.MovieSkip(new CancellationToken(boxedToken));
        }
        catch (Exception ex)
        {
            Logger.Error($"[EnhancePatch] DisableTitleMovie native detour failed: {ex}");
        }
    }
}
