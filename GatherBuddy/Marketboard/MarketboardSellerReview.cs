namespace GatherBuddy.Marketboard;

internal enum MarketboardSellerReviewState { WaitingForRows, WaitingForRenderer, ScrollToMatch, Ready }

internal struct MarketboardSellerReview(MarketTravelDestination destination, ulong? excludedListing)
{
    private bool _hasVerifiedRow;
    private bool _bestVerified;
    private ulong _bestCost = ulong.MaxValue;

    public int BestRow { get; private set; } = -1;

    public void ObserveRow(int row, ulong listingId, bool hq, uint quantity, uint unitPrice, uint tax, bool verified)
    {
        _hasVerifiedRow |= verified;
        if (listingId == excludedListing || hq != destination.IsHq
            || destination.PurchaseAuthorization?.UnavailableListingIds?.Contains(listingId) == true
            || destination.PurchaseAuthorization?.Matches(quantity, unitPrice, tax) != true)
            return;

        var cost = (ulong)unitPrice * quantity + tax;
        if (cost < _bestCost || cost == _bestCost && verified && !_bestVerified)
        {
            BestRow = row;
            _bestCost = cost;
            _bestVerified = verified;
        }
    }

    public readonly MarketboardSellerReviewState GetState(int rowCount, int listingCount, bool requireComplete = false)
    {
        if (BestRow >= 0 && !_bestVerified)
            return MarketboardSellerReviewState.ScrollToMatch;
        if (!_hasVerifiedRow)
            return MarketboardSellerReviewState.WaitingForRenderer;
        // The UI adds logical rows in batches. A prefix cannot prove an offer is absent.
        if (rowCount < listingCount && (requireComplete || destination.PurchaseAuthorization != null && BestRow < 0))
            return MarketboardSellerReviewState.WaitingForRows;
        return MarketboardSellerReviewState.Ready;
    }
}
