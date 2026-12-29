#nullable enable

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

    public static bool IsWidthPositive(float width) =>
        width > 0f && !float.IsNaN(width) && !float.IsInfinity(width);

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
