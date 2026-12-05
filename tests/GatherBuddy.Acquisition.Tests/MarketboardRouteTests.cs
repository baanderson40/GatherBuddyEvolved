using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MarketboardRouteTests
{
    [Theory]
    [InlineData(0, 2)]
    [InlineData(5, 1)]
    public void FewerStopsPremiumComparesCoveringPlansIncludingBoardFees(int premium, int expectedTrips)
    {
        MarketListing[] offers = [Offer("A", 50, 20), Offer("B", 50, 20), Offer("C", 100, 22)];
        Assert.True(MarketboardShortagePlanner.TryPlanRoute(100, false, 3000, offers,
            "Home", "Home", false, premium, null, 0, out var route, out _));
        Assert.Equal(expectedTrips, route!.BoardTrips);
    }

    [Fact]
    public void OpenBoardGoesFirstAndBuyingOnHomeWorldCanReplaceTheReturnLeg()
    {
        MarketListing[] offers = [Offer("Home", 50, 20), Offer("Away", 50, 21)];
        Assert.True(MarketboardShortagePlanner.TryPlanRoute(100, false, 2050, offers,
            "Away", "Home", true, 0, null, 0, out var route, out _));
        Assert.Equal("Away", route!.Plan.Stacks[0].WorldName);
        Assert.Equal(1, route.BoardTrips);
        Assert.False(route.ReturnHome);
        Assert.Equal(2050UL, route.Plan.EstimatedGil);
        Assert.Equal(100UL, route.TravelGil);
    }

    [Fact]
    public void ALocalReplacementCanCoverTheRemainderWithoutIncreasingThePurchaseCap()
    {
        MarketListing[] offers = [Offer("Local", 8, 18), Offer("Away", 4, 10)];
        Assert.True(MarketboardShortagePlanner.TryPlanRoute(4, false, 144, offers,
            "Local", "Home", true, 0, "Local", 15, out var route, out _));
        Assert.Equal("Local", route!.Plan.Stacks[0].WorldName);
        Assert.Equal(0, route.BoardTrips);

        Assert.True(MarketboardShortagePlanner.TryPlanRoute(4, false, 143, offers,
            "Local", "Home", true, 0, "Local", 15, out route, out _));
        Assert.Equal("Away", route!.Plan.Stacks[0].WorldName);
    }

    [Fact]
    public void ReceiptsDoNotReviveRejectedTermsAndPartialLiveResultsPreserveOtherOffers()
    {
        var history = new MarketboardOfferHistory();
        var rejected = Offer("Mateus", 4, 145);
        var bought = Offer("Mateus", 8, 180, 10);
        var newOffer = Offer("Mateus", 4, 146, 11);
        var offscreen = Offer("Mateus", 54, 186);
        history.Reject(rejected, [bought]);
        history.Purchase(bought);
        Assert.Equal(new[] { newOffer, offscreen }, history.Merge([rejected, Offer("Mateus", 8, 180), newOffer, offscreen]));
    }

    private static MarketListing Offer(string world, int quantity, int unit, ulong id = 0)
        => new() { WorldName = world, Quantity = quantity, PricePerUnit = unit, ListingId = id, TotalTax = 0 };
}
