using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Marketboard;

// One item, quality and world. Live results can be partial, so keep unrelated cached offers.
internal sealed class MarketboardOfferHistory
{
    private readonly List<MarketListing> _rejected = [];
    private readonly List<MarketListing> _purchased = [];
    private IReadOnlyList<MarketListing> _live = [];
    private readonly HashSet<ulong> _unavailableListingIds = [];
    public IReadOnlySet<ulong> UnavailableListingIds => _unavailableListingIds;
    public bool HasLiveReplacement { get; private set; }

    public void Reject(MarketListing offer, IReadOnlyList<MarketListing>? live)
    {
        _rejected.Add(offer);
        if (live == null) return;
        SetLiveOffers(live);
    }

    public void MarkUnavailable(ulong listingId, IReadOnlyList<MarketListing> live)
    {
        _unavailableListingIds.Add(listingId);
        SetLiveOffers(live);
    }

    private void SetLiveOffers(IReadOnlyList<MarketListing> live)
    {
        _live = live;
        HasLiveReplacement = live.Count > 0;
    }

    public void Purchase(MarketListing offer) => _purchased.Add(offer);

    public IEnumerable<MarketListing> Merge(IEnumerable<MarketListing> cached)
    {
        var live = _live.Where(offer => !_purchased.Any(purchase => SameListing(purchase, offer))
            && !_unavailableListingIds.Contains(offer.ListingId)
            && !_rejected.Any(rejected => SameRejectedTerms(rejected, offer))).ToArray();
        var seenLiveIds = _live.Where(offer => offer.ListingId != 0).Select(offer => offer.ListingId).ToHashSet();
        var anonymousOverlap = _live.Concat(_purchased.Where(purchase => !seenLiveIds.Contains(purchase.ListingId)))
            .GroupBy(Terms).ToDictionary(group => group.Key, group => group.Count());
        foreach (var offer in live) yield return offer;
        foreach (var offer in cached)
        {
            if (_rejected.Any(rejected => SameRejectedTerms(rejected, offer))
                || _unavailableListingIds.Contains(offer.ListingId)
                || _purchased.Any(purchase => SameListing(purchase, offer))
                || seenLiveIds.Contains(offer.ListingId)) continue;
            var terms = Terms(offer);
            if (offer.ListingId == 0 && anonymousOverlap.TryGetValue(terms, out var count) && count > 0)
            {
                anonymousOverlap[terms] = count - 1;
                continue;
            }
            yield return offer;
        }
    }

    private static (int Quantity, int UnitPrice) Terms(MarketListing offer) => (offer.Quantity, offer.PricePerUnit);
    private static bool SameListing(MarketListing left, MarketListing right)
        => left.ListingId != 0 && left.ListingId == right.ListingId;

    private static bool SameRejectedTerms(MarketListing rejected, MarketListing offer)
        => (rejected.ListingId == 0 || offer.ListingId == 0 || SameListing(rejected, offer))
            && Terms(rejected) == Terms(offer)
            && (rejected.TotalTax == offer.TotalTax || offer.StackTotalWithTax <= rejected.StackTotalWithTax);
}
