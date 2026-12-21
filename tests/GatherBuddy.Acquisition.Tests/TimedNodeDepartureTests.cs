using GatherBuddy.AutoGather;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class TimedNodeDepartureTests
{
    private const long Open = 1_000_000;
    private const long Close = Open + 300_000; // five minute window

    [Fact]
    public void ZeroDelayKeepsTheWindowUnchanged()
    {
        Assert.True(TimedNodeDeparture.TryShiftStart(Open, Close, 0, 20, out var start));
        Assert.Equal(Open, start);
    }

    [Fact]
    public void DelayIsMeasuredFromWindowOpenPlusPrecognition()
    {
        // Eligible when real time >= open + 30s; checks use real time + 20s precognition.
        Assert.True(TimedNodeDeparture.TryShiftStart(Open, Close, 30, 20, out var start));
        Assert.Equal(Open + 50_000, start);
        var realAtOpenPlus29 = Open + 29_000;
        var realAtOpenPlus30 = Open + 30_000;
        Assert.True(realAtOpenPlus29 + 20_000 < start);
        Assert.True(realAtOpenPlus30 + 20_000 >= start);
    }

    [Fact]
    public void RestartingMidWindowOnlyWaitsForTheRemainingTime()
    {
        TimedNodeDeparture.TryShiftStart(Open, Close, 30, 0, out var start);
        Assert.True(Open + 10_000 < start);   // 10s in: still waiting (20s left)
        Assert.True(Open + 45_000 >= start);  // 45s in: travel at once
    }

    [Fact]
    public void DelayPastTheEndOfTheWindowSkipsTheSpawn()
        => Assert.False(TimedNodeDeparture.TryShiftStart(Open, Close, 400, 0, out _));
}
