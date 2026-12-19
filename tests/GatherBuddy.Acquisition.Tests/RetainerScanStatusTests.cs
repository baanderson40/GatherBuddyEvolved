using System;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Plan M6: first-run, partial and stale scan states.
public class RetainerScanStatusTests
{
    private const ulong Char = 100, Ret1 = 11, Ret2 = 12;
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private static RetainerInventoryCache CacheWith(params (ulong Retainer, TimeSpan Age)[] captures)
    {
        var cache = new RetainerInventoryCache();
        foreach (var (retainer, age) in captures)
            cache.RecordCapture(Char, retainer, true, [new RetainerSlot(5, 1, false)], Now - age);
        return cache;
    }

    [Fact]
    public void NeverScannedWhenNothingCaptured()
    {
        var status = RetainerScanStatusCalculator.Compute(new RetainerInventoryCache(), Char, [Ret1, Ret2], Now, Day);

        Assert.Equal(RetainerScanState.NeverScanned, status.State);
        Assert.Contains("has not been scanned yet", status.Message(Now));
    }

    [Fact]
    public void PartialWhenSomeOwnedRetainersUnscanned()
    {
        var status = RetainerScanStatusCalculator.Compute(CacheWith((Ret1, TimeSpan.FromMinutes(5))), Char, [Ret1, Ret2], Now, Day);

        Assert.Equal(RetainerScanState.Partial, status.State);
        Assert.Equal((2, 1), (status.Owned, status.Scanned));
        Assert.Contains("1 of 2", status.Message(Now));
    }

    [Fact]
    public void StaleWhenAllScannedButOneOlderThanThreshold()
    {
        var cache = CacheWith((Ret1, TimeSpan.FromMinutes(5)), (Ret2, TimeSpan.FromHours(30)));

        var status = RetainerScanStatusCalculator.Compute(cache, Char, [Ret1, Ret2], Now, Day);

        Assert.Equal(RetainerScanState.Stale, status.State);
        Assert.Equal(1, status.StaleCount);
        Assert.Contains("30 hours", status.Message(Now));
    }

    [Fact]
    public void FreshHasNoMessage()
    {
        var status = RetainerScanStatusCalculator.Compute(CacheWith((Ret1, TimeSpan.FromHours(1))), Char, [Ret1], Now, Day);

        Assert.Equal(RetainerScanState.Fresh, status.State);
        Assert.Equal(string.Empty, status.Message(Now));
    }

    [Fact]
    public void ZeroThresholdDisablesStaleWarnings()
    {
        var status = RetainerScanStatusCalculator.Compute(CacheWith((Ret1, TimeSpan.FromDays(30))), Char, [Ret1], Now, TimeSpan.Zero);

        Assert.Equal(RetainerScanState.Fresh, status.State);
    }

    [Fact]
    public void UnreadableRosterFallsBackToCachedRetainers()
    {
        var status = RetainerScanStatusCalculator.Compute(CacheWith((Ret1, TimeSpan.FromHours(1))), Char, [], Now, Day);

        Assert.Equal(RetainerScanState.Fresh, status.State);
        Assert.Equal(1, status.Owned);
    }

    [Fact]
    public void NoCharacterOrNoRetainersReportsNoRetainers()
    {
        Assert.Equal(RetainerScanState.NoRetainers,
            RetainerScanStatusCalculator.Compute(new RetainerInventoryCache(), 0, [Ret1], Now, Day).State);
        Assert.Equal(RetainerScanState.NoRetainers,
            RetainerScanStatusCalculator.Compute(new RetainerInventoryCache(), Char, [], Now, Day).State);
    }

    [Fact]
    public void ScannedRetainerNoLongerOwnedDoesNotCountTowardRoster()
    {
        var cache = CacheWith((Ret1, TimeSpan.FromHours(1)), (Ret2, TimeSpan.FromHours(1)));

        var status = RetainerScanStatusCalculator.Compute(cache, Char, [Ret2], Now, Day);

        Assert.Equal((1, 1), (status.Owned, status.Scanned));
    }
}
