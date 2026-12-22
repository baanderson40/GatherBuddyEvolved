using System;
using Dalamud.Game.Text.SeStringHandling;
using GatherBuddy.Marketboard;

namespace GatherBuddy.Gui;

internal sealed partial class MarketboardPurchaseCapture
{
    private void OnErrorToast(ref SeString message, ref bool isHandled)
    {
        if (!_armed || !_requestSeen) return;
        var text = message.TextValue;
        _purchaseSettlement?.ObserveError(text);
        Add($"Error toast after purchase request for listing {_selectedListingId}: {text}");
    }

    private void TickGuidedSettlement()
    {
        var now = _clock.Elapsed.TotalSeconds;
        var settlement = _purchaseSettlement;
        var readable = TryReadPurchaseBalances(_requestedItemId, out var gil, out var items);
        if (_requestMatchesSelected && settlement != null && readable && settlement.ObserveBalances(gil, items))
        {
            _status = "Receipt and inventory/gil changes match";
            Add($"Purchase settled: item={_requestedItemId}, count={_baselineItemCount}->{items}, gil={_baselineGil}->{gil}.");
            if (_automaticPurchaseAuthorization?.MaximumStackTotal.HasValue == true)
                _lastSettledCraftingListingId = _selectedListingId;
            if (_automaticPurchaseAuthorization?.Announce == true)
                global::GatherBuddy.Plugin.Communicator.Print($"Market Board purchase complete: {_requestedQuantity:N0}x {_requiredItemName} for {_expectedTotal:N0} gil.");
            RecordGuidedPurchaseAttempt(true, true, _requestedItemId, _requestedQuantity, _expectedTotal, _status,
                purchasedListing: _selectedQuantity <= int.MaxValue && _selectedUnitPrice <= int.MaxValue
                    ? new MarketListing { ListingId = _selectedListingId, Quantity = (int)_selectedQuantity,
                        PricePerUnit = (int)_selectedUnitPrice, TotalTax = _selectedTax } : null);
            EndCapture();
            return;
        }

        if (_refreshingPurchase)
        {
            if (now >= _deadline || !_requestMatchesSelected || !readable || settlement?.CanRefresh != true)
            {
                FailGuidedSettlement("Could not verify unchanged balances and refreshed seller results after the transaction error.");
                return;
            }

            try
            {
                var refresh = GatherBuddy.MarketboardTravel!.TickRejectedListingRefresh(out var offers, out _status);
                if (refresh == MarketboardPurchaseCleanupState.Waiting) return;
                if (refresh == MarketboardPurchaseCleanupState.Failed)
                {
                    FailGuidedSettlement(_status);
                    return;
                }
                if (!settlement.CanReplan(offers))
                {
                    FailGuidedSettlement("The submitted listing is still present after refreshing seller results.");
                    return;
                }

                _status = $"Listing {_selectedListingId} disappeared after a transaction error; gil and item count are unchanged.";
                Add(_status);
                RecordGuidedPurchaseAttempt(false, true, _requestedItemId, 0, 0, _status,
                    offers, unavailableListingId: _selectedListingId);
                EndCapture();
            }
            catch (Exception ex)
            {
                FailGuidedSettlement($"Could not refresh seller results: {ex.GetBaseException().Message}");
            }
            return;
        }

        if (now < _deadline) return;
        if (_automaticPurchaseAuthorization?.MaximumStackTotal.HasValue == true
            && _requestMatchesSelected && readable && settlement?.CanRefresh == true
            && GatherBuddy.MarketboardTravel is { } travel)
        {
            if (!travel.BeginRejectedListingRefresh(out var reason))
            {
                FailGuidedSettlement(reason);
                return;
            }
            _refreshingPurchase = true;
            _deadline = now + 20;
            _status = $"Transaction error and empty receipt; refreshing seller results for listing {_selectedListingId}.";
            Add(_status);
            return;
        }

        FailGuidedSettlement(_receiptSeen
            ? "Receipt or inventory/gil settlement did not match the submitted purchase."
            : "No purchase receipt arrived before the settlement deadline.");
    }

    private void FailGuidedSettlement(string reason)
    {
        RecordSettlement("Unverified purchase.");
        _status = reason;
        Add(reason);
        RecordGuidedPurchaseAttempt(false, false, _requestedItemId, 0, 0, reason);
        EndCapture();
    }
}
