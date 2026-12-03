using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MarketboardShortagePlannerTests
{
    private static MarketListing Offer(int unitPrice, int quantity, bool hq = false, string world = "Faerie", uint? tax = null)
        => new() { PricePerUnit = unitPrice, Quantity = quantity, IsHq = hq, WorldName = world, TotalTax = tax };

    [Fact]
    public void ChoosesLowerWholeStackTotalRatherThanLowestUnitPrice()
    {
        var offers = new[] { Offer(16, 50), Offer(20, 13) };

        Assert.True(MarketboardShortagePlanner.TryPlan(3, false, 2000, offers,
             out var plan, out _));
        Assert.Equal(13u, plan!.PlannedQuantity);
        Assert.Equal(273ul, plan.EstimatedGil);
        Assert.Equal(20, plan.Stacks.Single().PricePerUnit);
    }

    [Fact]
    public void AllowsCheaperWholeStackOverage()
    {
        var offers = new[] { Offer(100, 10), Offer(150, 8) };

        Assert.True(MarketboardShortagePlanner.TryPlan(8, false, 2000, offers,
            out var plan, out _));
        Assert.Equal(10u, plan!.PlannedQuantity);
        Assert.Equal(1050ul, plan.EstimatedGil);
        Assert.Equal(2u, plan.Overage);
    }

    [Fact]
    public void UsesActualTaxWhenAvailableAndFiltersQuality()
    {
        var offers = new[] { Offer(100, 10, tax: 50), Offer(104, 10, tax: 0), Offer(1, 10, hq: true) };

        Assert.True(MarketboardShortagePlanner.TryPlan(10, false, 5000, offers,
             out var plan, out _));
        Assert.Equal(1040ul, plan!.EstimatedGil);
        Assert.Equal(104, plan.Stacks.Single().PricePerUnit);
    }

    [Theory]
    [InlineData(800, 840, "Faerie")]
    [InlineData(800, 920, "Faerie")]
    [InlineData(800, 921, "Jenova")]
    [InlineData(700, 840, "Jenova")]
    public void StaysOnlyWithinThePremiumOverTheNextAvailablePlan(int awayCost, int localCost, string expected)
    {
        var offers = new[] { Offer(awayCost, 1, world: "Jenova", tax: 0), Offer(localCost, 1, tax: 0) };

        Assert.True(MarketboardShortagePlanner.TryPlan(1, false, 2000, offers,
            out var plan, out _, localWorld: "Faerie", stayPremiumPercent: 15));
        Assert.Equal(expected, plan!.Stacks[0].WorldName);
    }

    [Fact]
    public void ComparesWholeCoveringPlansAndBuysTheLocalStackFirst()
    {
        var offers = new[] { Offer(40, 1, world: "Jenova", tax: 0), Offer(70, 1, tax: 0),
            Offer(50, 2, world: "Cactuar", tax: 0) };

        Assert.True(MarketboardShortagePlanner.TryPlan(2, false, 110, offers,
            out var plan, out _, localWorld: "Faerie", stayPremiumPercent: 15));
        Assert.Equal(110ul, plan!.EstimatedGil);
        Assert.Equal("Faerie", plan.Stacks[0].WorldName);

        Assert.True(MarketboardShortagePlanner.TryPlan(2, false, 109, offers,
            out plan, out _, localWorld: "Faerie", stayPremiumPercent: 15));
        Assert.Equal("Cactuar", plan!.Stacks[0].WorldName);
    }

    [Fact]
    public void DoesNotAddAnUnneededLocalStackToACompleteAwayPlan()
    {
        var offers = new[] { Offer(50, 2, world: "Jenova", tax: 0), Offer(5, 1, tax: 0) };

        Assert.True(MarketboardShortagePlanner.TryPlan(2, false, 1000, offers,
            out var plan, out _, localWorld: "Faerie", stayPremiumPercent: 15));
        Assert.Equal("Jenova", Assert.Single(plan!.Stacks).WorldName);
    }

    [Fact]
    public void CraftingApprovalUsesTheExactQuantityAndTaxInclusiveTotal()
    {
        var crafting = new MarketboardPurchaseAuthorization(13, 0, null, 273);
        Assert.True(crafting.Matches(13, 20, 13));
        Assert.False(crafting.Matches(13, 20, 14));
        Assert.False(crafting.Matches(12, 20, 12));

        var manual = new MarketboardPurchaseAuthorization(13, 18, null);
        Assert.True(manual.Matches(13, 18, 11));
        Assert.False(manual.Matches(13, 20, 13));
    }

    [Fact]
    public void RejectsCombinationOverRemainingGilBudget()
    {
        var offers = new[] { Offer(100, 6), Offer(100, 6) };

        Assert.False(MarketboardShortagePlanner.TryPlan(10, false, 1220, offers,
            out _, out var reason));
        Assert.Contains("within 1220 gil", reason);
    }

    [Fact]
    public void UsesEachCachedListingAtMostOnce()
    {
        Assert.False(MarketboardShortagePlanner.TryPlan(20, false, 5000,
            new[] { Offer(100, 10) }, out _, out _));
    }
}
