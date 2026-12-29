#nullable enable

using System;

namespace AbyssMod.Services;

/// <summary>Action for a queued <c>BaseEasyLayoutGroup</c> evaluated in <c>FlushPending</c>.</summary>
public enum PendingFlushAction
{
    WaitInactive,
    RunLayoutAndComplete,
    WaitActiveZeroWidth,
    Drop,
}

/// <summary>
/// Pure decision policy for deferring and retrying <c>BaseEasyLayoutGroup.LayoutUpdate</c>
/// when wrapped <c>TextMeshProUGUI</c> children are inactive or have not yet materialized a positive width.
/// </summary>
public static class EasyLayoutRefreshPolicy
{
    public const int MaxActiveZeroWidthAttempts = 4;
    public const float MarginChangeEpsilon = 0.01f;

    public static bool IsWidthPositive(float width) =>
        width > 0f && !float.IsNaN(width) && !float.IsInfinity(width);

    public static bool IsWidthConstrainedLayout(bool isHorizontalLayout, bool fitsWidth) =>
        !isHorizontalLayout && !fitsWidth;

    public static bool DidMarginChange(
        float previousWidth,
        float currentWidth,
        float previousHeight,
        float currentHeight
    ) =>
        DidDimensionChange(previousWidth, currentWidth)
        || DidDimensionChange(previousHeight, currentHeight);

    private static bool DidDimensionChange(float previous, float current)
    {
        bool prevNaN = float.IsNaN(previous);
        bool currNaN = float.IsNaN(current);
        if (prevNaN || currNaN)
            return prevNaN != currNaN;

        if (float.IsInfinity(previous) || float.IsInfinity(current))
            return previous != current;

        return Math.Abs(previous - current) > MarginChangeEpsilon;
    }

    public static PendingFlushAction EvaluatePendingFlush(
        bool isActiveAndEnabled,
        bool hasWrappedChildren,
        bool anyZeroWidth,
        int activeZeroWidthAttempts
    )
    {
        if (!isActiveAndEnabled)
            return PendingFlushAction.WaitInactive;

        if (!hasWrappedChildren)
            return PendingFlushAction.Drop;

        if (!anyZeroWidth)
            return PendingFlushAction.RunLayoutAndComplete;

        return activeZeroWidthAttempts + 1 < MaxActiveZeroWidthAttempts
            ? PendingFlushAction.WaitActiveZeroWidth
            : PendingFlushAction.Drop;
    }
}
