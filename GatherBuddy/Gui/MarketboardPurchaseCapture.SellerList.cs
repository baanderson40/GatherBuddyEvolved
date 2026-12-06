using System;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;

namespace GatherBuddy.Gui;

internal sealed partial class MarketboardPurchaseCapture
{
    private readonly List<string> _sellerListTrace = [];
    private bool _sellerListCapture;
    private double _sellerListStarted;
    private double _sellerListNextPoll;
    private string _sellerListLastSnapshot = string.Empty;

    private unsafe void DrawSellerListCapture()
    {
        if (!ImGui.CollapsingHeader("Seller list capture")) return;
        ImGui.TextWrapped("Open seller results manually. Start capture, then scroll by hand or use the button below. No offer is selected.");
        var canScroll = !_armed && !_guidedTravelTrace && !_manualListingCapture
            && !CraftingGatherBridge.IsAcquiringMaterials
            && GatherBuddy.MarketboardTravel?.HasStandalonePurchase != true
            && GatherBuddy.MarketboardTravel?.Coordinator.BlocksAutomation != true;
        if (_sellerListCapture)
        {
            if (ImGui.Button("Stop seller list capture")) StopSellerListCapture();
            ImGui.BeginDisabled(!canScroll || !_sellerListCapture);
            if (ImGui.Button("Scroll to last loaded row") && TryGetSellerList(out var list, out var search))
            {
                var count = Math.Min(list->GetItemCount(), (int)Math.Min(search->ListingCount, 100));
                if (count > 0)
                {
                    CaptureSellerListSnapshot();
                    AddSellerListTrace($"Plugin scroll requested to row {count - 1} (zero-based).");
                    list->ScrollToItem((short)(count - 1));
                }
            }
            ImGui.EndDisabled();
        }
        else if (ImGui.Button("Start seller list capture"))
        {
            _sellerListTrace.Clear();
            _sellerListLastSnapshot = string.Empty;
            _sellerListStarted = _clock.Elapsed.TotalSeconds;
            _sellerListNextPoll = _sellerListStarted;
            _sellerListCapture = true;
            Dalamud.Framework.Update += PollSellerList;
            CaptureSellerListSnapshot();
        }

        if (_sellerListTrace.Count == 0) return;
        if (ImGui.Button("Copy seller list trace"))
            ImGui.SetClipboardText(string.Join(Environment.NewLine, _sellerListTrace));
        ImGui.TextWrapped(_sellerListTrace[^1]);
    }

    private void PollSellerList(IFramework framework)
    {
        var now = _clock.Elapsed.TotalSeconds;
        if (now >= _sellerListStarted + 120)
        {
            AddSellerListTrace("Capture ended after 120 seconds.");
            StopSellerListCapture();
            return;
        }
        if (now < _sellerListNextPoll) return;
        _sellerListNextPoll = now + 0.1;
        CaptureSellerListSnapshot();
    }

    private void StopSellerListCapture()
    {
        if (!_sellerListCapture) return;
        _sellerListCapture = false;
        Dalamud.Framework.Update -= PollSellerList;
    }

    private unsafe void CaptureSellerListSnapshot()
    {
        var snapshot = "Seller results are closed or not ready.";
        if (TryGetSellerList(out var list, out var search))
        {
            var reported = (int)search->ListingCount;
            var logicalRows = list->GetItemCount();
            var readable = new List<string>();
            var rendered = new List<int>();
            var listings = (MarketBoardListing*)((byte*)search + 0x30);
            for (var row = 0; row < Math.Min(reported, 100); row++)
            {
                var listing = listings[row];
                if (listing.ListingId != 0 && listing.ItemId == search->SearchItemId && listing.Quantity > 0 && listing.UnitPrice > 0)
                    readable.Add($"{row}:{listing.ListingId}/{(listing.IsHqItem ? "HQ" : "NQ")}/{listing.Quantity}x{listing.UnitPrice}+{listing.TotalTax}t");
                if (row >= logicalRows) continue;
                var renderer = list->GetItemRenderer(row);
                if (renderer != null && renderer->ListItemIndex == row && renderer->ComponentNode != null
                    && renderer->ComponentNode->Component != null)
                    rendered.Add(row);
            }
            snapshot = $"world={Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId}; item={search->SearchItemId}; "
                + $"reported={reported}; logicalRows={logicalRows}; readableProxyRows={readable.Count}; "
                + $"rendered=[{string.Join(",", rendered)}]; data=[{string.Join(";", readable)}].";
        }
        if (snapshot == _sellerListLastSnapshot) return;
        _sellerListLastSnapshot = snapshot;
        AddSellerListTrace(snapshot);
    }

    private static unsafe bool TryGetSellerList(out AtkComponentList* list, out InfoProxyItemSearch* search)
    {
        list = null;
        search = null;
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearchResult>("ItemSearchResult", out var addon)
            || addon == null || !addon->AtkUnitBase.IsVisible || addon->Results == null)
            return false;
        var info = InfoModule.Instance();
        if (info == null) return false;
        search = (InfoProxyItemSearch*)info->GetInfoProxyById(InfoProxyId.ItemSearch);
        list = addon->Results;
        return search != null && search->SearchItemId != 0;
    }

    private void AddSellerListTrace(string message)
    {
        var line = $"+{_clock.Elapsed.TotalSeconds - _sellerListStarted:F3}s {message}";
        _sellerListTrace.Add(line);
        if (_sellerListTrace.Count > 120) _sellerListTrace.RemoveAt(0);
        GatherBuddy.Log.Information($"[Market Board seller list] {line}");
    }
}
