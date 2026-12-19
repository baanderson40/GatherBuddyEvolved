using System;
using System.Linq;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Retainer Inventory page row model.
public class RetainerInventoryRowsTests
{
    private const ulong Char = 100, Ret1 = 11, Ret2 = 12, Ret3 = 13;
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    [Fact]
    public void NeverScannedIsDistinctFromEmpty()
    {
        var cache = new RetainerInventoryCache();
        cache.RecordCapture(Char, Ret1, true, [], Now);

        var rows = RetainerInventoryRows.Build(cache, Char, [Ret1, Ret2], Now, Day);

        Assert.Equal(RetainerPageState.Empty, rows[0].State);
        Assert.Equal(RetainerPageState.NeverScanned, rows[1].State);
        Assert.Null(rows[1].CapturedAtUtc);
    }

    [Fact]
    public void ItemsCarryNqHqSplitAndAreSortedByItemId()
    {
        var cache = new RetainerInventoryCache();
        cache.RecordCapture(Char, Ret1, true, [new(9, 5, false), new(3, 2, true), new(3, 4, false)], Now);

        var row = RetainerInventoryRows.Build(cache, Char, [Ret1], Now, Day).Single();

        Assert.Equal(RetainerPageState.HasItems, row.State);
        Assert.Equal([new RetainerPageItem(3, 4, 2), new RetainerPageItem(9, 5, 0)], row.Items);
        Assert.Equal(11, row.TotalItems);
    }

    [Fact]
    public void StaleFollowsThresholdAndZeroDisablesIt()
    {
        var cache = new RetainerInventoryCache();
        cache.RecordCapture(Char, Ret1, true, [new(3, 1, false)], Now - TimeSpan.FromHours(30));

        Assert.True(RetainerInventoryRows.Build(cache, Char, [Ret1], Now, Day).Single().IsStale);
        Assert.False(RetainerInventoryRows.Build(cache, Char, [Ret1], Now, TimeSpan.Zero).Single().IsStale);
        Assert.False(RetainerInventoryRows.Build(cache, Char, [Ret1], Now, TimeSpan.FromHours(48)).Single().IsStale);
    }

    [Fact]
    public void RowsFollowRosterOrderAndDropRetainersNoLongerOwned()
    {
        var cache = new RetainerInventoryCache();
        cache.RecordCapture(Char, Ret1, true, [new(3, 1, false)], Now);
        cache.RecordCapture(Char, Ret2, true, [new(3, 1, false)], Now);

        var rows = RetainerInventoryRows.Build(cache, Char, [Ret3, Ret2], Now, Day);

        Assert.Equal([Ret3, Ret2], rows.Select(r => r.RetainerId).ToArray());
        Assert.Equal([1, 2], rows.Select(r => r.Position).ToArray());
    }

    [Fact]
    public void UnreadableRosterFallsBackToCachedRetainers()
    {
        var cache = new RetainerInventoryCache();
        cache.RecordCapture(Char, Ret2, true, [new(3, 1, false)], Now);

        var rows = RetainerInventoryRows.Build(cache, Char, [], Now, Day);

        Assert.Equal(Ret2, rows.Single().RetainerId);
    }

    [Fact]
    public void NoCharacterGivesNoRows()
        => Assert.Empty(RetainerInventoryRows.Build(new RetainerInventoryCache(), 0, [Ret1], Now, Day));
}
