using GatherBuddy.AutoGather.Lists;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class GatherInventoryDemandTests
{
    [Fact]
    public void PlayerOnlyListRemainsUnsatisfiedByRetainerStock()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(1000, useRetainerInventory: false);
        demand.Add(500, useRetainerInventory: true);

        Assert.Equal(900, demand.GetRemaining(playerInventory: 100, totalInventory: 2100));
    }

    [Fact]
    public void BagStockCountsOnceAcrossPlayerOnlyAndRetainerAwareLists()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(1000, useRetainerInventory: false);
        demand.Add(500, useRetainerInventory: true);

        // 100 in bags covers 100 of the 1500 total; it cannot also count toward the retainer-aware 500.
        Assert.Equal(1400, demand.GetRemaining(playerInventory: 100, totalInventory: 100));
        Assert.Equal(500, demand.GetRemaining(playerInventory: 1000, totalInventory: 1000));
        Assert.Equal(0, demand.GetRemaining(playerInventory: 1000, totalInventory: 1500));
        Assert.Equal(0, demand.GetRemaining(playerInventory: 1000, totalInventory: 2500));
    }

    [Theory]
    [InlineData(0, 0, 3000)]       // Nothing yet: all four lists.
    [InlineData(2250, 0, 750)]     // Old cutoff: three retainer-aware copies were credited by the same bag stock.
    [InlineData(500, 2500, 250)]   // Total met, but the ignore-retainers copy still needs 750 in bags.
    [InlineData(750, 2250, 0)]     // 750 in bags and 3000 overall.
    [InlineData(3000, 0, 0)]
    public void FourCopiesOfAListWithOneIgnoringRetainersNeedEveryQuantity(int bags, int retainers, int expected)
    {
        var demand = new GatherInventoryDemand();
        demand.Add(750, useRetainerInventory: false);
        demand.Add(750, useRetainerInventory: true);
        demand.Add(750, useRetainerInventory: true);
        demand.Add(750, useRetainerInventory: true);

        var progress = demand.GetProgress(bags, retainers, retainerInventoryAvailable: true);
        Assert.Equal(expected, progress.Remaining);
        Assert.Equal(3000, progress.CombinedTarget);
        Assert.Equal(expected == 0, progress.IsSatisfied);
    }

    [Fact]
    public void AllRetainerAwareListsAddUpAgainstCombinedStock()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(750, useRetainerInventory: true);
        demand.Add(750, useRetainerInventory: true);

        Assert.Equal(500, demand.GetRemaining(playerInventory: 400, totalInventory: 1000));
        Assert.Equal(0, demand.GetRemaining(playerInventory: 0, totalInventory: 1500));
    }

    [Fact]
    public void SamePolicyListQuantitiesRemainAdditive()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(100, useRetainerInventory: false);
        demand.Add(200, useRetainerInventory: false);

        Assert.Equal(250, demand.GetRemaining(playerInventory: 50, totalInventory: 500));
    }

    [Fact]
    public void RetainerAwareRequirementUsesCurrentCombinedCount()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(500, useRetainerInventory: true);

        Assert.Equal(0, demand.GetRemaining(playerInventory: 100, totalInventory: 800));
        Assert.Equal(200, demand.GetRemaining(playerInventory: 100, totalInventory: 300));
    }

    [Fact]
    public void UnavailableRetainerInventoryMakesAllListTargetsPlayerOnly()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(1000, useRetainerInventory: false);
        demand.Add(500, useRetainerInventory: true);

        var progress = demand.GetProgress(playerInventory: 100, retainerInventory: 0,
            retainerInventoryAvailable: false);

        Assert.Equal(1400, progress.Remaining);
        Assert.Equal(1500, progress.PlayerOnlyTarget);
        Assert.Equal(0, progress.RetainerAwareTarget);
        Assert.Equal(0, progress.CombinedTarget);
        Assert.False(progress.NeedsRetainerInventory);
    }

    [Fact]
    public void ProgressHidesFulfilledPolicyIndependently()
    {
        var demand = new GatherInventoryDemand();
        demand.Add(1000, useRetainerInventory: false);
        demand.Add(1500, useRetainerInventory: true);

        var retainerSatisfied = demand.GetProgress(playerInventory: 126, retainerInventory: 2400,
            retainerInventoryAvailable: true);
        Assert.True(retainerSatisfied.NeedsPlayerOnlyInventory);
        Assert.False(retainerSatisfied.NeedsRetainerInventory);

        var playerSatisfied = demand.GetProgress(playerInventory: 1000, retainerInventory: 0,
            retainerInventoryAvailable: true);
        Assert.False(playerSatisfied.NeedsPlayerOnlyInventory);
        Assert.True(playerSatisfied.NeedsRetainerInventory);

        var stillShortOverall = demand.GetProgress(playerInventory: 1000, retainerInventory: 500,
            retainerInventoryAvailable: true);
        Assert.False(stillShortOverall.IsSatisfied);
        Assert.True(stillShortOverall.NeedsRetainerInventory);

        var allSatisfied = demand.GetProgress(playerInventory: 1000, retainerInventory: 1500,
            retainerInventoryAvailable: true);
        Assert.True(allSatisfied.IsSatisfied);
        Assert.False(allSatisfied.NeedsPlayerOnlyInventory);
        Assert.False(allSatisfied.NeedsRetainerInventory);
    }
}
