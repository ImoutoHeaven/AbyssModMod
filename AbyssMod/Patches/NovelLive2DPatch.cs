using System;
using System.Collections.Generic;
using AbyssMod.Services;
using HarmonyLib;
using Project.Novel;
using UnityEngine;

namespace AbyssMod.Patches;

/// <summary>
/// 移除 Live2D 马赛克效果及其队列分段、可选隐藏眼镜、以及 Ctrl+滚轮无级缩放。
/// </summary>
[HarmonyPatch]
internal static class NovelLive2DPatch
{
    private const string DrawableShaderName = "Abyss/Live2DUnlit";
    private const int MosaicFrontQueue = 2502;
    private const float NovelLive2DScaleSaveDelay = 1f;

    private static readonly Dictionary<IntPtr, RenderState> RenderStates = new();
    private static readonly Dictionary<IntPtr, (Transform Root, Vector3 OriginalScale)> NovelLive2DOriginalScales = new();
    private static readonly NovelLive2DScaleState NovelLive2DScale = new(
        NovelLive2DScaleSaveDelay
    );

    private sealed class RenderState
    {
        internal Camera Camera;
        internal bool NativeMosaic;
        private readonly HashSet<IntPtr> _models = new();
        private readonly List<MeshRenderer> _hiddenRenderers = new();
        private readonly List<(Material Material, int Queue)> _renderQueues = new();

        internal void Apply(NovelLive2DObject model, bool hideMosaic, bool hideGlasses)
        {
            if (model == null || !_models.Add(model.Pointer))
                return;
            var drawables = model.GetDrawables();
            if (drawables == null)
                return;
            foreach (var drawable in drawables)
            {
                if (drawable == null)
                    continue;
                string name = drawable.name;
                bool mosaic = name.StartsWith("Mosaic", StringComparison.Ordinal);
                bool hide =
                    (hideMosaic && mosaic)
                    || (
                        hideGlasses && name.Contains("glasses", StringComparison.OrdinalIgnoreCase)
                    );
                if (!hideMosaic && !hide)
                    continue;
                var renderer = drawable.GetComponent<MeshRenderer>();
                if (renderer == null)
                    continue;
                if (hide && !renderer.forceRenderingOff)
                {
                    _hiddenRenderers.Add(renderer);
                    renderer.forceRenderingOff = true;
                }
                if (!hideMosaic || mosaic)
                    continue;
                var material = renderer.sharedMaterial;
                var shader = material != null ? material.shader : null;
                if (
                    shader == null
                    || shader.name != DrawableShaderName
                    || material.renderQueue != MosaicFrontQueue
                )
                    continue;
                // Restore only the compositor's front-pass override, not the model's sorting.
                _renderQueues.Add((material, material.renderQueue));
                material.renderQueue = shader.renderQueue;
            }
        }

        internal void Restore()
        {
            foreach (var (material, queue) in _renderQueues)
                if (material != null)
                    material.renderQueue = queue;
            foreach (var renderer in _hiddenRenderers)
                if (renderer != null)
                    renderer.forceRenderingOff = false;
            _renderQueues.Clear();
            _hiddenRenderers.Clear();
            _models.Clear();
            Camera = null;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(NovelLive2DController),
        nameof(NovelLive2DController.OnBeginCameraRendering)
    )]
    public static bool BeginCameraRendering(NovelLive2DController __instance, Camera camera)
    {
        if (camera != __instance._baseCamera && camera != __instance._mosaicCamera)
            return true;

        if (!RenderStates.TryGetValue(__instance.Pointer, out var state))
        {
            state = new RenderState();
            RenderStates.Add(__instance.Pointer, state);
        }
        state.Restore();
        state.Camera = camera;
        state.NativeMosaic = Config.DynamicMosaic.Value;
        bool hideGlasses = Config.HideNovelGlasses.Value;
        if (state.NativeMosaic && !hideGlasses)
            return true;
        try
        {
            if (__instance._l2dObjects != null)
                foreach (var model in __instance._l2dObjects.Values)
                    state.Apply(model, !state.NativeMosaic, hideGlasses);
            state.Apply(__instance._currentL2dObject, !state.NativeMosaic, hideGlasses);
        }
        catch
        {
            ReleaseController(__instance);
            throw;
        }
        // The native callbacks only manage the Mosaic compositor's mesh clipping.
        return state.NativeMosaic;
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(NovelLive2DController),
        nameof(NovelLive2DController.OnEndCameraRendering)
    )]
    public static bool EndCameraRendering(NovelLive2DController __instance, Camera camera)
    {
        if (!RenderStates.TryGetValue(__instance.Pointer, out var state) || state.Camera != camera)
            return true;
        bool nativeMosaic = state.NativeMosaic;
        state.Restore();
        return nativeMosaic;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NovelLive2DController), nameof(NovelLive2DController.Setup))]
    public static void BeginNovelLive2DScale(NovelLive2DController __instance)
    {
        var root = __instance?._canvasRoot;
        if (root == null)
            return;

        if (!NovelLive2DOriginalScales.TryGetValue(root.Pointer, out var entry))
        {
            entry = (root, root.localScale);
            NovelLive2DOriginalScales[root.Pointer] = entry;
        }
        root.localScale = ScaleNovelLive2D(
            entry.OriginalScale,
            NovelLive2DScale.Current(Config.NovelLive2DScale.Value)
        );
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelLive2DController), nameof(NovelLive2DController.Release))]
    public static void ReleaseController(NovelLive2DController __instance)
    {
        if (__instance == null)
            return;

        if (RenderStates.Remove(__instance.Pointer, out var state))
            state.Restore();

        var root = __instance._canvasRoot;
        if (root != null && NovelLive2DOriginalScales.Remove(root.Pointer, out var entry))
            root.localScale = entry.OriginalScale;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelLive2DController), nameof(NovelLive2DController.OnDisable))]
    public static void DisableController(NovelLive2DController __instance) =>
        ReleaseController(__instance);

    internal static void UpdateNovelLive2DScale()
    {
        if (NovelLive2DScale.ShouldSave(Time.unscaledTime))
            SaveNovelLive2DScale();

        bool controlPressed =
            Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        if (NovelLive2DOriginalScales.Count == 0 || !controlPressed)
            return;

        if (
            NovelLive2DScale.TryAdjust(
                Input.mouseScrollDelta.y,
                Time.unscaledTime,
                Config.NovelLive2DScale.Value,
                out _
            )
        )
            ApplyNovelLive2DScale();
    }

    internal static void ReloadNovelLive2DScale()
    {
        if (NovelLive2DScale.Reload(Config.NovelLive2DScale.Value, out _))
            ApplyNovelLive2DScale();
    }

    internal static void FlushNovelLive2DScale()
    {
        if (NovelLive2DScale.ShouldSave(float.PositiveInfinity))
            SaveNovelLive2DScale();
    }

    internal static void Reset()
    {
        foreach (var state in RenderStates.Values)
            state.Restore();
        RenderStates.Clear();
        NovelLive2DOriginalScales.Clear();
    }

    private static void ApplyNovelLive2DScale()
    {
        float scale = NovelLive2DScale.Current(Config.NovelLive2DScale.Value);
        foreach (var (_, (root, originalScale)) in NovelLive2DOriginalScales)
            if (root != null)
                root.localScale = ScaleNovelLive2D(originalScale, scale);
    }

    private static Vector3 ScaleNovelLive2D(Vector3 originalScale, float scale) =>
        new(originalScale.x * scale, originalScale.y * scale, originalScale.z);

    private static void SaveNovelLive2DScale()
    {
        Config.NovelLive2DScale.Value = NovelLive2DScale.Current(
            Config.NovelLive2DScale.Value
        );
        NovelLive2DScale.MarkSaved();
    }
}
