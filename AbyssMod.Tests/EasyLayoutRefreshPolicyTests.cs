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

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void IsWidthConstrainedLayout_MatchesOnlyVerticalWithoutFitWidth(
        bool isHorizontal,
        bool fitsWidth,
        bool expected
    )
    {
        Assert.Equal(expected, EasyLayoutRefreshPolicy.IsWidthConstrainedLayout(isHorizontal, fitsWidth));
    }

    [Fact]
    public void DidMarginChange_HandlesEpsilonChangesAndNonFiniteValues()
    {
        Assert.False(EasyLayoutRefreshPolicy.DidMarginChange(430f, 430f, 50f, 50f));
        Assert.False(EasyLayoutRefreshPolicy.DidMarginChange(430f, 430.009f, 50f, 50.01f));
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(430f, 430.02f, 50f, 50f));
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(430f, 430f, 50f, 49.98f));
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(0f, 430f, 0f, 0f));

        Assert.False(EasyLayoutRefreshPolicy.DidMarginChange(float.NaN, float.NaN, 50f, 50f));
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(float.NaN, 430f, 50f, 50f));
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(430f, float.NaN, 50f, 50f));
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(430f, 430f, float.NaN, 50f));

        Assert.False(
            EasyLayoutRefreshPolicy.DidMarginChange(
                float.PositiveInfinity,
                float.PositiveInfinity,
                float.NegativeInfinity,
                float.NegativeInfinity
            )
        );
        Assert.True(
            EasyLayoutRefreshPolicy.DidMarginChange(
                float.PositiveInfinity,
                float.NegativeInfinity,
                50f,
                50f
            )
        );
        Assert.True(EasyLayoutRefreshPolicy.DidMarginChange(430f, float.PositiveInfinity, 50f, 50f));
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
