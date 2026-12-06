using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MarketboardSellerReviewTests
{
    private static readonly MarketTravelDestination PeacockOre = new(93, "Excalibur", "Primal", 5119, "Peacock Ore", false,
        new MarketboardPurchaseAuthorization(9, 189, null, MaximumStackTotal: 1786));

    [Fact]
    public void WaitsForSecondBatchThenScrollsToAuthorizedRow()
    {
        var firstBatch = Observe(10);
        Assert.Equal(MarketboardSellerReviewState.WaitingForRows, firstBatch.GetState(10, 50));
        Assert.Equal(-1, firstBatch.BestRow);

        // The game adds the next batch without scrolling. Row 16 is logical but off-screen.
        var secondBatch = Observe(20);
        Assert.Equal(MarketboardSellerReviewState.ScrollToMatch, secondBatch.GetState(20, 50));
        Assert.Equal(16, secondBatch.BestRow);

        var scrolled = Observe(20, row16Verified: true);
        Assert.Equal(MarketboardSellerReviewState.Ready, scrolled.GetState(20, 50));
        Assert.Equal(16, scrolled.BestRow);
    }

    [Fact]
    public void OnlyHandsOffNoMatchAfterAllLogicalRowsAreAvailable()
    {
        var partial = Observe(10, includeMatch: false);
        Assert.Equal(MarketboardSellerReviewState.WaitingForRows, partial.GetState(10, 50));

        var complete = Observe(50, includeMatch: false);
        Assert.Equal(MarketboardSellerReviewState.Ready, complete.GetState(50, 50));
        Assert.Equal(-1, complete.BestRow);
    }

    [Fact]
    public void RefreshWithoutPurchaseAuthorizationWaitsForCompleteList()
    {
        var review = new MarketboardSellerReview(PeacockOre with { PurchaseAuthorization = null }, excludedListing: null);
        review.ObserveRow(0, 1, false, 99, 188, 930, verified: true);
        Assert.Equal(MarketboardSellerReviewState.WaitingForRows, review.GetState(10, 50, requireComplete: true));
        Assert.Equal(MarketboardSellerReviewState.Ready, review.GetState(50, 50, requireComplete: true));
    }

    private static MarketboardSellerReview Observe(int logicalRows, bool row16Verified = false, bool includeMatch = true)
    {
        var review = new MarketboardSellerReview(PeacockOre, excludedListing: null);
        for (var row = 0; row < logicalRows; row++)
        {
            var listingId = (ulong)row + 1;
            if (row == 16 && includeMatch)
                review.ObserveRow(row, listingId, false, 9, 189, 85, row16Verified);
            else
                review.ObserveRow(row, listingId, false, 99, 188, 930, row < 10 && !row16Verified);
        }
        return review;
    }
}
