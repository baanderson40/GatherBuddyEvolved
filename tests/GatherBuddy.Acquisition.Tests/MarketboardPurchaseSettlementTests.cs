using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MarketboardPurchaseSettlementTests
{
    private const ulong Submitted = 3870281798396645;
    private const ulong Replacement = 3870281798410366;
    private const uint Item = 5261;
    private const uint GilBefore = 594274756;
    private const uint ItemsBefore = 3;
    private const uint Quantity = 99;
    private const uint Total = 25987;
    private const string Error = "Unable to complete market transaction.";

    [Fact]
    public void EmptyReceiptAndErrorAllowReplanOnlyAfterExactListingDisappears()
    {
        var settlement = Create();
        settlement.ObserveReceipt(0, 0);
        Assert.False(settlement.ObserveBalances(GilBefore, ItemsBefore));
        Assert.False(settlement.CanRefresh);
        Assert.True(settlement.ObserveError(Error));
        Assert.True(settlement.CanRefresh);
        Assert.False(settlement.CanReplan(null));
        Assert.False(settlement.CanReplan([Offer(Submitted), Offer(Replacement)]));
        Assert.True(settlement.CanReplan([Offer(Replacement)]));

        var history = new MarketboardOfferHistory();
        history.MarkUnavailable(Submitted, [Offer(Replacement)]);
        var offers = history.Merge([Offer(Submitted), Offer(Replacement)]);
        Assert.Equal(Replacement, Assert.Single(offers).ListingId);

        var destination = new MarketTravelDestination(55, "Lamia", "Primal", Item, "Aqueous Whetstone", false,
            new MarketboardPurchaseAuthorization(Quantity, 0, null, Total)
                { UnavailableListingIds = history.UnavailableListingIds });
        var review = new MarketboardSellerReview(destination, excludedListing: null);
        review.ObserveRow(0, Submitted, false, Quantity, 250, 1237, verified: true);
        review.ObserveRow(1, Replacement, false, Quantity, 250, 1237, verified: true);
        Assert.Equal(1, review.BestRow);
    }

    [Fact]
    public void BalanceChangePreventsRecoveryEvenIfLaterSnapshotMatchesBaseline()
    {
        var settlement = Create();
        settlement.ObserveError(Error);
        settlement.ObserveReceipt(0, 0);
        Assert.False(settlement.ObserveBalances(GilBefore - Total, ItemsBefore));
        Assert.False(settlement.ObserveBalances(GilBefore, ItemsBefore));
        Assert.False(settlement.CanReplan([Offer(Replacement)]));
    }

    [Fact]
    public void MatchingReceiptCanSettleAfterInventoryUpdates()
    {
        var settlement = Create();
        settlement.ObserveError(Error);
        settlement.ObserveReceipt(0, 0);
        settlement.ObserveReceipt(Item, Quantity);
        Assert.False(settlement.ObserveBalances(GilBefore, ItemsBefore));
        Assert.False(settlement.CanRefresh);
        Assert.True(settlement.ObserveBalances(GilBefore - Total, ItemsBefore + Quantity));
    }

    [Fact]
    public void OtherReceiptOrToastDoesNotAuthorizeRefresh()
    {
        var settlement = Create();
        settlement.ObserveReceipt(0, 0);
        Assert.False(settlement.ObserveError("Unrelated error."));
        Assert.False(settlement.CanRefresh);
        settlement.ObserveError(Error);
        settlement.ObserveReceipt(Item, 1);
        Assert.False(settlement.CanReplan([Offer(Replacement)]));
    }

    private static MarketboardPurchaseSettlement Create() => new(Item, Quantity, Total, Submitted, GilBefore, ItemsBefore);

    private static MarketListing Offer(ulong id) => new()
    {
        ListingId = id, WorldName = "Lamia", DataCenter = "Primal", Quantity = (int)Quantity, PricePerUnit = 250, TotalTax = 1237,
    };
}
