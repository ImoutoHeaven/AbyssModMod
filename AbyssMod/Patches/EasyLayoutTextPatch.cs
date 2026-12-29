using System;
using System.Collections.Generic;
using AbyssMod.Services;
using HarmonyLib;
using Project;
using TMPro;
using UnityEngine;

namespace AbyssMod.Patches;

/// <summary>
/// Unity 6000.3.8f1 / TMP fix for <see cref="BaseEasyLayoutGroup"/>:
/// ensures wrapped <see cref="TextMeshProUGUI"/> descendants under width-constrained
/// vertical layouts have materialized <c>m_marginWidth</c> and <c>m_isPreferredHeightDirty = true</c>
/// before <see cref="BaseEasyLayoutGroup.LayoutUpdate"/> queries preferred height,
/// without leaving an orphaned <c>m_isLayoutDirty = true</c> that breaks <c>Cull()</c>.
/// </summary>
[HarmonyPatch]
public static class EasyLayoutTextPatch
{
    private const int MaxPendingLayouts = 128;
    private const int MaxParentWalkDepth = 16;

    private sealed class PendingLayoutEntry
    {
        public BaseEasyLayoutGroup Group;
        public int ActiveZeroWidthAttempts;
    }

    private static readonly Dictionary<IntPtr, PendingLayoutEntry> PendingLayouts = new();
    private static readonly List<IntPtr> PendingKeyBuffer = new();

    [ThreadStatic]
    private static HashSet<IntPtr> _activeLayouts;

    [ThreadStatic]
    private static bool _inFlush;

    [HarmonyPrefix]
    [HarmonyPatch(typeof(BaseEasyLayoutGroup), nameof(BaseEasyLayoutGroup.LayoutUpdate))]
    public static void BeforeLayoutUpdate(BaseEasyLayoutGroup __instance)
    {
        if (__instance == null)
            return;

        IntPtr ptr = __instance.Pointer;
        if (ptr == IntPtr.Zero)
            return;

        _activeLayouts ??= new HashSet<IntPtr>();
        if (!_activeLayouts.Add(ptr))
            return;

        try
        {
            if (!__instance.isActiveAndEnabled)
            {
                if (!_inFlush)
                    Enqueue(__instance);
                return;
            }

            ScanWrappedChildren(__instance, preparePositiveWidth: true, out _, out bool anyZeroWidth);

            if (!_inFlush && anyZeroWidth)
                Enqueue(__instance);
        }
        catch (Exception e)
        {
            Logger.Warn($"EasyLayoutTextPatch.BeforeLayoutUpdate failed: {e.Message}");
        }
        finally
        {
            _activeLayouts.Remove(ptr);
        }
    }

    /// <summary>
    /// Coalesces direct TMP text mutations (e.g., async LLM refresh or F8 toggle) by
    /// enqueuing the outermost enclosing <see cref="BaseEasyLayoutGroup"/> for the next frame.
    /// </summary>
    public static void NotifyTextChanged(TMP_Text tmp)
    {
        if (tmp == null)
            return;

        try
        {
            TextMeshProUGUI uiTmp = tmp.TryCast<TextMeshProUGUI>();
            if (uiTmp == null || !IsWordWrapped(uiTmp))
                return;

            BaseEasyLayoutGroup outermost = FindOutermostLayoutGroup(uiTmp);
            if (outermost != null)
                Enqueue(outermost);
        }
        catch (Exception e)
        {
            Logger.Warn($"EasyLayoutTextPatch.NotifyTextChanged failed: {e.Message}");
        }
    }

    /// <summary>
    /// Zero-allocation fast path when no layouts are pending.
    /// Called every frame from <see cref="Hotkey"/>.
    /// </summary>
    public static void FlushPending()
    {
        if (PendingLayouts.Count == 0)
            return;

        PendingKeyBuffer.Clear();
        foreach (IntPtr key in PendingLayouts.Keys)
            PendingKeyBuffer.Add(key);

        foreach (IntPtr key in PendingKeyBuffer)
        {
            if (!PendingLayouts.TryGetValue(key, out PendingLayoutEntry entry))
                continue;

            try
            {
                BaseEasyLayoutGroup group = entry.Group;
                if (group == null || !group)
                {
                    PendingLayouts.Remove(key);
                    continue;
                }

                bool active = group.isActiveAndEnabled;
                bool hasWrapped = false;
                bool anyZeroWidth = false;
                if (active)
                    ScanWrappedChildren(group, preparePositiveWidth: false, out hasWrapped, out anyZeroWidth);

                switch (EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                            active,
                            hasWrapped,
                            anyZeroWidth,
                            entry.ActiveZeroWidthAttempts))
                {
                    case PendingFlushAction.WaitInactive:
                        break;

                    case PendingFlushAction.WaitActiveZeroWidth:
                        entry.ActiveZeroWidthAttempts++;
                        break;

                    case PendingFlushAction.Drop:
                        PendingLayouts.Remove(key);
                        break;

                    case PendingFlushAction.RunLayoutAndComplete:
                        PendingLayouts.Remove(key);
                        bool prevFlush = _inFlush;
                        _inFlush = true;
                        try
                        {
                            group.LayoutUpdate();
                        }
                        finally
                        {
                            _inFlush = prevFlush;
                        }
                        break;
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"EasyLayoutTextPatch.FlushPending failed: {e.Message}");
                PendingLayouts.Remove(key);
            }
        }
    }

    private static void ScanWrappedChildren(
        BaseEasyLayoutGroup group,
        bool preparePositiveWidth,
        out bool hasWrappedChildren,
        out bool anyZeroWidth
    )
    {
        hasWrappedChildren = false;
        anyZeroWidth = false;

        var children = group.GetComponentsInChildren<TextMeshProUGUI>(false);
        if (children == null || children.Length == 0)
            return;

        foreach (TextMeshProUGUI child in children)
        {
            if (child == null || !IsWordWrapped(child))
                continue;

            hasWrappedChildren = true;

            BaseEasyLayoutGroup controllingGroup = FindControllingLayoutGroup(child, group);
            if (!IsWidthConstrainedGroup(controllingGroup))
                continue;

            RectTransform rectTransform = child.rectTransform;
            float width = rectTransform != null ? rectTransform.rect.width : 0f;

            if (EasyLayoutRefreshPolicy.IsWidthPositive(width))
            {
                if (preparePositiveWidth)
                {
                    float prevMarginWidth = child.m_marginWidth;
                    float prevMarginHeight = child.m_marginHeight;
                    child.ComputeMarginSize();
                    child.m_isPreferredHeightDirty = true;

                    if (EasyLayoutRefreshPolicy.DidMarginChange(
                            prevMarginWidth,
                            child.m_marginWidth,
                            prevMarginHeight,
                            child.m_marginHeight))
                    {
                        child.m_havePropertiesChanged = true;
                        child.SetVerticesDirty();
                    }
                }
            }
            else
            {
                anyZeroWidth = true;
            }
        }
    }

    private static BaseEasyLayoutGroup FindControllingLayoutGroup(
        TextMeshProUGUI child,
        BaseEasyLayoutGroup rootGroup
    )
    {
        Transform current = child.transform;
        Transform rootTransform = rootGroup.transform;
        for (int depth = 0; depth < MaxParentWalkDepth && current != null; depth++)
        {
            BaseEasyLayoutGroup candidate = current.GetComponent<BaseEasyLayoutGroup>();
            if (candidate != null && candidate.enabled)
                return candidate;

            if (rootTransform != null && current.Pointer == rootTransform.Pointer)
                break;

            current = current.parent;
        }

        return rootGroup;
    }

    private static bool IsWidthConstrainedGroup(BaseEasyLayoutGroup layoutGroup)
    {
        bool isHorizontal = layoutGroup.TryCast<EasyHorizontalLayoutGroup>() != null;
        BaseEasyHVLayoutGroup hv = layoutGroup.TryCast<BaseEasyHVLayoutGroup>();
        bool fitsWidth = hv != null && hv._thisSizeFitWidth;
        return EasyLayoutRefreshPolicy.IsWidthConstrainedLayout(isHorizontal, fitsWidth);
    }

    private static bool IsWordWrapped(TextMeshProUGUI tmp)
    {
        TextWrappingModes mode = tmp.textWrappingMode;
        return mode == TextWrappingModes.Normal || mode == TextWrappingModes.PreserveWhitespace;
    }

    private static BaseEasyLayoutGroup FindOutermostLayoutGroup(TMP_Text tmp)
    {
        BaseEasyLayoutGroup current = tmp.GetComponentInParent<BaseEasyLayoutGroup>();
        if (current == null)
            return null;

        for (int depth = 0; depth < MaxParentWalkDepth; depth++)
        {
            Transform parent = current.transform != null ? current.transform.parent : null;
            if (parent == null)
                break;

            BaseEasyLayoutGroup next = parent.GetComponentInParent<BaseEasyLayoutGroup>();
            if (next == null || next.Pointer == current.Pointer)
                break;

            current = next;
        }

        return current;
    }

    private static void Enqueue(BaseEasyLayoutGroup group)
    {
        IntPtr ptr = group.Pointer;
        if (ptr == IntPtr.Zero)
            return;

        if (PendingLayouts.TryGetValue(ptr, out PendingLayoutEntry existing))
        {
            existing.Group = group;
            existing.ActiveZeroWidthAttempts = 0;
            return;
        }

        if (PendingLayouts.Count >= MaxPendingLayouts)
            PruneDeadPending();

        if (PendingLayouts.Count >= MaxPendingLayouts)
            return;

        PendingLayouts[ptr] = new PendingLayoutEntry
        {
            Group = group,
            ActiveZeroWidthAttempts = 0,
        };
    }

    private static void PruneDeadPending()
    {
        PendingKeyBuffer.Clear();
        foreach (var pair in PendingLayouts)
        {
            try
            {
                if (pair.Value.Group == null || !pair.Value.Group)
                    PendingKeyBuffer.Add(pair.Key);
            }
            catch
            {
                PendingKeyBuffer.Add(pair.Key);
            }
        }

        foreach (IntPtr key in PendingKeyBuffer)
            PendingLayouts.Remove(key);
    }
}
