using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Plan section 5, group C: stock source selection, native source and Allagan adapter.
public class RetainerStockSourceTests
{
    private const ulong Char = 100, Ret1 = 11, Ret2 = 12, Ret3 = 13;
    private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);

    private static RetainerInventoryCache CacheWith(params (ulong Retainer, RetainerSlot[] Slots)[] captures)
    {
        var cache = new RetainerInventoryCache();
        foreach (var (retainer, slots) in captures)
            cache.RecordCapture(Char, retainer, true, slots, T0);
        return cache;
    }

    private static NativeRetainerStockSource Native(RetainerInventoryCache cache, params ulong[] owned)
        => new(cache, () => Char, () => owned);

    [Fact]
    public void C1_GetTotalEqualsSumOfPerRetainerNqPlusHq()
    {
        var source = Native(
            CacheWith((Ret1, [new(5, 10, false), new(5, 2, true)]), (Ret2, [new(5, 7, false)])),
            Ret1, Ret2);

        var counts = source.GetCounts(5);

        Assert.Equal(19, source.GetTotal(5));
        Assert.Equal(source.GetTotal(5), counts.Sum(c => c.NQ + c.HQ));
        Assert.Equal(new[] { Ret1, Ret2 }, counts.Select(c => c.RetainerId).ToArray());
    }

    [Fact]
    public void C2_UnknownRetainerIsReportedUnknownNotZeroAndSourceIsIncomplete()
    {
        var source = Native(CacheWith((Ret1, [new(5, 10, false)])), Ret1, Ret2);

        var counts = source.GetCounts(5);

        Assert.True(counts.Single(c => c.RetainerId == Ret1).IsKnown);
        var unknown = counts.Single(c => c.RetainerId == Ret2);
        Assert.False(unknown.IsKnown);
        Assert.Equal(RetainerFreshnessKind.NeverScanned, unknown.Freshness.Kind);
        Assert.False(source.IsComplete);
    }

    [Fact]
    public void C2_SourceIsCompleteOnceEveryOwnedRetainerHasASnapshot()
    {
        var source = Native(CacheWith((Ret1, []), (Ret2, [new(5, 1, false)])), Ret1, Ret2);
        Assert.True(source.IsComplete);
    }

    [Fact]
    public void C2_VerifiedEmptyDiffersFromNeverScanned()
    {
        var source = Native(CacheWith((Ret1, [])), Ret1, Ret2);
        var counts = source.GetCounts(5);

        Assert.True(counts.Single(c => c.RetainerId == Ret1).IsKnown);
        Assert.False(counts.Single(c => c.RetainerId == Ret2).IsKnown);
    }

    [Fact]
    public void NativeRosterFallsBackToCachedRetainersWhenGameRosterUnreadable()
    {
        var source = Native(CacheWith((Ret1, [new(5, 4, false)])));

        Assert.Equal([Ret1], source.GetOwnedRetainerIds());
        Assert.Equal(4, source.GetTotal(5));
    }

    [Fact]
    public void NativeIsNotReadyWithoutCharacterOrData()
    {
        Assert.False(new NativeRetainerStockSource(new RetainerInventoryCache(), () => Char, () => [Ret1]).IsReady);
        Assert.False(new NativeRetainerStockSource(CacheWith((Ret1, [])), () => 0, () => [Ret1]).IsReady);
        Assert.True(Native(CacheWith((Ret1, [])), Ret1).IsReady);
    }

    [Fact]
    public void D3_NativeSnapshotWithAllRetainersScannedIsCompleteWithSplitCounts()
    {
        var source = Native(CacheWith((Ret1, [new(5, 10, false), new(5, 2, true)]), (Ret2, [new(5, 3, false)])), Ret1, Ret2);

        Assert.Equal((13, 2, true), RetainerStockSnapshots.Resolve(source, 5));
    }

    [Fact]
    public void D3_NativeSnapshotWithUnscannedRetainerIsIncompleteSoNoQualityPullIsPlannedFromIt()
    {
        var source = Native(CacheWith((Ret1, [new(5, 10, false)])), Ret1, Ret2);

        var (nq, hq, complete) = RetainerStockSnapshots.Resolve(source, 5);

        Assert.False(complete);
        Assert.Equal((10, 0), (nq, hq));
    }
}
