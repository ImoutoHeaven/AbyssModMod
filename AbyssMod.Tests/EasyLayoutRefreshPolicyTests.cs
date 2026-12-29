#nullable enable

using AbyssMod.Services;
using Xunit;

namespace AbyssMod.Tests;

public class EasyLayoutRefreshPolicyTests
{
    [Fact]
    public void IsWidthPositive_ValidatesFinitePositiveValues()
    {
        Assert.True(EasyLayoutRefreshPolicy.IsWidthPositive(1f));
        Assert.True(EasyLayoutRefreshPolicy.IsWidthPositive(430.5f));
        Assert.False(EasyLayoutRefreshPolicy.IsWidthPositive(0f));
        Assert.False(EasyLayoutRefreshPolicy.IsWidthPositive(-10f));
        Assert.False(EasyLayoutRefreshPolicy.IsWidthPositive(float.NaN));
        Assert.False(EasyLayoutRefreshPolicy.IsWidthPositive(float.PositiveInfinity));
        Assert.False(EasyLayoutRefreshPolicy.IsWidthPositive(float.NegativeInfinity));
    }

    [Fact]
    public void EvaluatePendingFlush_WaitsIndefinitelyWhileInactive()
    {
        for (int frame = 0; frame < 15; frame++)
        {
            Assert.Equal(
                PendingFlushAction.WaitInactive,
                EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                    isActiveAndEnabled: false,
                    hasWrappedChildren: false,
                    anyZeroWidth: true,
                    activeZeroWidthAttempts: 0
                )
            );
        }

        // Even if activeZeroWidthAttempts was already near max, inactive still waits without dropping.
        Assert.Equal(
            PendingFlushAction.WaitInactive,
            EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                isActiveAndEnabled: false,
                hasWrappedChildren: true,
                anyZeroWidth: true,
                activeZeroWidthAttempts: EasyLayoutRefreshPolicy.MaxActiveZeroWidthAttempts
            )
        );
    }

    [Fact]
    public void EvaluatePendingFlush_DropsWhenActiveWithNoWrappedChildren()
    {
        Assert.Equal(
            PendingFlushAction.Drop,
            EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                isActiveAndEnabled: true,
                hasWrappedChildren: false,
                anyZeroWidth: false,
                activeZeroWidthAttempts: 0
            )
        );
    }

    [Fact]
    public void EvaluatePendingFlush_RunsAndCompletesWhenActiveWithPositiveWidths()
    {
        Assert.Equal(
            PendingFlushAction.RunLayoutAndComplete,
            EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                isActiveAndEnabled: true,
                hasWrappedChildren: true,
                anyZeroWidth: false,
                activeZeroWidthAttempts: 2
            )
        );
    }

    [Fact]
    public void EvaluatePendingFlush_RetriesZeroWidthUntilMaxAttemptsThenDrops()
    {
        int max = EasyLayoutRefreshPolicy.MaxActiveZeroWidthAttempts;
        for (int attempts = 0; attempts < max - 1; attempts++)
        {
            Assert.Equal(
                PendingFlushAction.WaitActiveZeroWidth,
                EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                    isActiveAndEnabled: true,
                    hasWrappedChildren: true,
                    anyZeroWidth: true,
                    activeZeroWidthAttempts: attempts
                )
            );
        }

        Assert.Equal(
            PendingFlushAction.Drop,
            EasyLayoutRefreshPolicy.EvaluatePendingFlush(
                isActiveAndEnabled: true,
                hasWrappedChildren: true,
                anyZeroWidth: true,
                activeZeroWidthAttempts: max - 1
            )
        );
    }
}
