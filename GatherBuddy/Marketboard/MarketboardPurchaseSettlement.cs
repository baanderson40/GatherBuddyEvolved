using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Marketboard;

internal sealed class MarketboardPurchaseSettlement(uint itemId, uint quantity, uint total, ulong listingId, uint gilBefore, uint itemsBefore)
{
    private const string TransactionError = "Unable to complete market transaction.";
    private bool _transactionError;
    private bool _emptyReceipt;
    private bool _matchingReceipt;
    private bool _unexpectedReceipt;
    private bool _balancesObserved;
    private bool _balancesChanged;

    public bool ObserveError(string text)
    {
        var matches = text.Trim().Equals(TransactionError, System.StringComparison.Ordinal);
        _transactionError |= matches;
        return matches;
    }

    public void ObserveReceipt(uint receivedItem, uint receivedQuantity)
    {
        if (receivedItem == itemId && receivedQuantity == quantity)
            _matchingReceipt = true;
        else if (receivedItem == 0 && receivedQuantity == 0)
            _emptyReceipt = true;
        else
            _unexpectedReceipt = true;
    }

    public bool ObserveBalances(uint gil, uint items)
    {
        _balancesObserved = true;
        _balancesChanged |= gil != gilBefore || items != itemsBefore;
        return _matchingReceipt && !_unexpectedReceipt
            && (ulong)gil + total == gilBefore && (ulong)itemsBefore + quantity == items;
    }

    public bool CanRefresh => listingId != 0 && _transactionError && _emptyReceipt
        && !_matchingReceipt && !_unexpectedReceipt && _balancesObserved && !_balancesChanged;

    public bool CanReplan(IReadOnlyList<MarketListing>? completeRefresh)
        => CanRefresh && completeRefresh != null && !completeRefresh.Any(offer => offer.ListingId == listingId);
}
