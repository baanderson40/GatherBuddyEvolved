using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MarketboardCleanupWindowTests
{
    [Fact]
    public void WaitsForReadinessAndCanSettleAfterSecondAttempt()
    {
        var window = new MarketboardCleanupWindow("ItemDetail");
        window.Observe(At(0), 1, ready: false);
        window.Observe(At(300), 1, ready: true);
        Assert.False(window.CanClose(At(500)));
        Assert.True(window.CanClose(At(600)));
        window.RecordAttempt(At(600));
        Assert.False(window.CanClose(At(1500)));
        Assert.True(window.CanClose(At(1600)));
        window.RecordAttempt(At(1600));
        window.Observe(At(1700), 0, ready: false);
        Assert.False(window.IsStablyClosed(At(1900)));
        Assert.True(window.IsStablyClosed(At(2000)));
    }

    [Fact]
    public void ExhaustsThreeAttemptsAndGivesTheLastCloseTimeToSettle()
    {
        var window = new MarketboardCleanupWindow("ItemDetail");
        window.Observe(At(0), 1, ready: true);
        foreach (var time in new[] { 300, 1300, 2300 })
        {
            Assert.True(window.CanClose(At(time)));
            window.RecordAttempt(At(time));
        }
        Assert.False(window.Exhausted(At(3200)));
        Assert.True(window.Exhausted(At(3300)));
        Assert.False(window.CanClose(At(3300)));
    }

    [Fact]
    public void ReappearingAddonResetsStabilityWithoutResettingAttempts()
    {
        var window = new MarketboardCleanupWindow("ItemDetail");
        window.Observe(At(0), 1, ready: true);
        window.RecordAttempt(At(300));
        window.Observe(At(900), 0, ready: false);
        window.Observe(At(1100), 2, ready: true);
        Assert.False(window.IsStablyClosed(At(1300)));
        Assert.False(window.CanClose(At(1300)));
        Assert.True(window.CanClose(At(1400)));
        Assert.Equal(1, window.Attempts);
    }

    private static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
}
