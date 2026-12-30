using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures;
using GatherBuddy.Marketboard;
using GatherBuddy.RebornUI;
using RebornMaterial;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;

namespace GatherBuddy.Gui;

public partial class VulcanWindow
{
    private uint _mbSelectedItemId;
    private bool _mbRequestFocus;
    private string _mbSearch = string.Empty;
    private bool _mbShowRecent;
    private bool _mbResultsDirty = true;
    private List<MarketCatalogItem> _mbResults = new();
    private string? _mbLookupKey;
    private MarketTravelDestination? _mbTravelMenuDestination;
    private string _mbTravelMenuWorld = string.Empty;
    private string _mbTravelMenuError = string.Empty;

    private void DrawMarketboardPage()
    {
        if (GatherBuddy.MarketboardService is not { } service)
        {
            M3Widgets.EmptyState("##mbUnavailable", "Marketboard unavailable", "The marketboard service could not start.", FontAwesomeIcon.ChartLine);
            return;
        }

        DrawMarketboard(service);
    }

    private void DrawMarketboard(MarketboardService service)
    {
        if (DrawSearchInputWithInlineClear("##marketSearch", "Search marketable items…", ref _mbSearch, 128))
        {
            _mbResultsDirty = true;
            if (!string.IsNullOrWhiteSpace(_mbSearch)) _mbShowRecent = false;
        }

        var home = service.GetHome();
        var scope = service.GetSelectedScope();
        ImGui.SetNextItemWidth(Math.Min(VulcanUiScaling.Scaled(220f), ImGui.GetContentRegionAvail().X * 0.55f));
        using (ImRaii.Disabled(home == null))
        {
            if (ImGui.BeginCombo("##marketScope", scope?.Label ?? "Waiting for character"))
            {
                if (home != null)
                {
                    var options = MarketScope.Options(home);
                    for (var i = 0; i < options.Count; i++)
                    {
                        if (i == 2) ImGui.Separator();
                        var option = options[i];
                        if (ImGui.Selectable(option.Label, option.Id == scope?.Id))
                        {
                            service.SelectScope(option);
                            scope = option;
                            _mbLookupKey = null;
                        }
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip(option.Id == MarketScope.CrossDcId ? "All North American DCs: Aether, Primal, Crystal, Dynamis."
                                : option.Id == MarketScope.CrossWorldId ? $"All worlds in {home.DataCenter}."
                                : option.Id == $"world:{home.WorldId}" ? "Your home world." : $"World in {home.DataCenter}.");
                    }
                }
                ImGui.EndCombo();
            }
        }
        ImGui.SameLine();
        var quality = (int)service.Preferences.Quality;
        ImGui.SetNextItemWidth(VulcanUiScaling.Scaled(110f));
        if (ImGui.Combo("##marketQuality", ref quality, "Any quality\0NQ only\0HQ only\0"))
        {
            service.Preferences.Quality = (MarketQuality)quality;
            GatherBuddy.Config.Save();
        }
        if (scope?.Id == MarketScope.CrossWorldId && home != null) ImGui.TextDisabled($"All worlds in {home.DataCenter}");
        if (home == null) ImGui.TextWrapped("Log in to resolve your home world and data center. No default DC is assumed.");

        if (scope != null && _mbSelectedItemId != 0)
        {
            var key = $"{_mbSelectedItemId}/{scope.Id}/{home?.WorldId}";
            if (_mbLookupKey != key && service.GetItem(_mbSelectedItemId) != null)
            {
                _mbLookupKey = key;
                service.Request(_mbSelectedItemId, scope);
            }
        }
        else if (scope == null) _mbLookupKey = null;

        DrawMarketTravelStatus();
        DrawMarketboardCancel();

        ImGui.Separator();
        var available = ImGui.GetContentRegionAvail();
        const string splitKey = "vulcan_marketboard";
        var defaultWidth = Math.Min(VulcanUiScaling.Scaled(270f), Math.Max(1f, available.X * 0.4f));
        var minLeft = VulcanUiScaling.Scaled(180f);
        var minRight = VulcanUiScaling.Scaled(300f);
        var listSize = new Vector2(PaneSplitter.LeftWidth(splitKey, available.X, defaultWidth, minLeft, minRight), Math.Max(1f, available.Y));
        using var panels = VulcanUiStyle.PushTheme();
        using (var list = ImRaii.Child("##marketItems", listSize, true))
        {
            if (list) DrawMarketboardItems(service);
        }
        ImGui.SameLine(0f, 0f);
        PaneSplitter.Draw(splitKey, "##marketSplitter", available.X, listSize.Y, defaultWidth, minLeft, minRight);
        ImGui.SameLine(0f, 0f);
        using (var detail = ImRaii.Child("##marketDetail", new Vector2(0, 0), true, ImGuiWindowFlags.HorizontalScrollbar))
        {
            if (detail) DrawMarketboardDetail(service, scope, (MarketQuality)quality);
        }
    }

    private void DrawMarketboardItems(MarketboardService service)
    {
        if (ImGui.RadioButton("Search##marketSearchView", !_mbShowRecent)) _mbShowRecent = false;
        ImGui.SameLine();
        if (ImGui.RadioButton("Recent##marketRecentView", _mbShowRecent)) _mbShowRecent = true;
        ImGui.Separator();
        if (_mbResultsDirty || service.CatalogError != null)
        {
            _mbResults = service.Search(_mbSearch).ToList();
            _mbResultsDirty = false;
        }
        if (service.CatalogError != null)
        {
            ImGui.TextWrapped(service.CatalogError);
            return;
        }
        var items = _mbShowRecent
            ? service.GetHistorySnapshot().Select(id => service.GetItem(id)
                ?? new MarketCatalogItem(id, service.GetItemName(id), service.GetItemIcon(id), false))
                .Where(item => item.Name.Contains(_mbSearch.Trim(), StringComparison.OrdinalIgnoreCase)).ToList()
            : _mbResults;

        if (_mbShowRecent)
        {
            if (service.HistoryWarning != null) ImGui.TextWrapped(service.HistoryWarning);
            if (ImGui.SmallButton("Clear History")) ImGui.OpenPopup("##confirmClearMarketHistory");
            if (ImGui.BeginPopup("##confirmClearMarketHistory"))
            {
                ImGui.TextUnformatted("Clear all recent market lookups?");
                if (ImGui.Button("Clear##confirmMarketClear"))
                {
                    service.ClearHistory();
                    _mbSelectedItemId = 0;
                    _mbLookupKey = null;
                    items.Clear();
                    ImGui.CloseCurrentPopup();
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel##cancelMarketClear")) ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
        }
        if (items.Count == 0)
        {
            ImGui.TextWrapped(_mbShowRecent ? "No matching recent lookups. Search for any marketable item."
                : string.IsNullOrWhiteSpace(_mbSearch) ? "Type an item name to search all marketable game items."
                : "No matching marketable items.");
            return;
        }
        ImGui.TextDisabled($"{items.Count:N0} items");
        using var results = ImRaii.Child("##marketResults", new Vector2(0, 0));
        if (!results) return;
        Ui.ClippedDraw(items, item =>
        {
            var iconSize = VulcanUiScaling.Scaled(24f, 24f);
            var texture = item.IconId == 0 ? null : Icons.DefaultStorage.TextureProvider
                .GetFromGameIcon(new GameIconLookup(item.IconId)).GetWrapOrDefault();
            if (texture == null) ImGui.Dummy(iconSize);
            else ImGui.Image(texture.Handle, iconSize);
            ImGui.SameLine();
            if (ImGui.Selectable($"{item.Name}##marketItem{item.ItemId}", _mbSelectedItemId == item.ItemId,
                    ImGuiSelectableFlags.None, new Vector2(0, iconSize.Y)))
            {
                _mbSelectedItemId = item.ItemId;
                _mbLookupKey = null;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{item.Name}\nItem #{item.ItemId}");
            if (!_mbShowRecent) return;
            if (!ImGui.BeginPopupContextItem($"##marketHistory{item.ItemId}")) return;
            if (ImGui.Selectable("Remove from history"))
            {
                service.RemoveFromHistory(item.ItemId);
                if (_mbSelectedItemId == item.ItemId) { _mbSelectedItemId = 0; _mbLookupKey = null; }
            }
            ImGui.EndPopup();
        }, VulcanUiScaling.Scaled(24f) + ImGui.GetStyle().ItemSpacing.Y);
    }

    private void DrawMarketboardDetail(MarketboardService service, MarketScope? scope, MarketQuality quality)
    {
        if (_mbSelectedItemId == 0) { ImGui.TextWrapped("Select an item to compare prices."); return; }
        ImGui.TextColored(ImGuiColors.ParsedGold, service.GetItemName(_mbSelectedItemId));
        if (service.GetItem(_mbSelectedItemId) == null)
        {
            ImGui.TextWrapped("This item is not marketable, or its game data is unavailable.");
            return;
        }
        if (scope == null) { ImGui.TextWrapped("Waiting for home-world identity before looking up prices."); return; }
        if (ImGui.Button("Refresh##marketRefresh")) service.Request(_mbSelectedItemId, scope, force: true);
        ImGui.SameLine();
        if (ImGui.Button("Universalis##marketWeb"))
        {
            try { Process.Start(new ProcessStartInfo($"https://universalis.app/market/{_mbSelectedItemId}") { UseShellExecute = true }); }
            catch (Exception ex) { GatherBuddy.Log.Warning($"[Marketboard] Could not open Universalis: {ex.Message}"); }
        }
        ImGui.SameLine();
        var statuses = service.Snapshot(_mbSelectedItemId, scope);
        var errors = statuses.Count(s => s.Error != null);
        var pending = statuses.Count(s => s.Pending);
        var available = statuses.Count(s => s.Data != null);
        var info = new System.Text.StringBuilder();
        info.AppendLine("Returned listings only, not exhaustive inventory.");
        info.Append("Universalis data may lag in-game availability.");
        if (pending > 0)
            info.AppendLine().Append($"Fetching {pending} of {statuses.Count} scope requests. Cached listings remain visible.");
        if (scope.Id == MarketScope.CrossDcId)
            info.AppendLine().Append($"Partial NA comparison status: {available}/{statuses.Count} DCs have data.");
        foreach (var status in statuses)
        {
            var state = status.Pending ? "refreshing" : status.Error != null ? $"failed: {status.Error}"
                : status.Data == null ? "not fetched" : status.Data.Listings.Count == 0 ? "no listings returned" : "available";
            if (status.Stale) state += " · stale cached data";
            info.AppendLine().Append($"{status.Target.Name}: {state}");
            if (status.FetchedAt != null)
                info.Append($"\nFetched: {MarketAge(status.FetchedAt)} · Latest source upload: {MarketAge(status.Data?.SourceUpdatedAt)}");
        }
        M3Widgets.HelpMarker(info.ToString());
        if (errors > 0 && ImGui.Button("Retry failed requests")) service.Request(_mbSelectedItemId, scope, force: true, failedOnly: true);
        ImGui.Separator();
        var all = statuses.Where(s => s.Data != null).SelectMany(s => s.Data!.Listings);
        var listings = MarketSearch.Listings(all, quality);
        if (listings.Count == 0)
        {
            if (available > 0) ImGui.TextWrapped(quality == MarketQuality.Any ? "No listings returned." : "No returned listings match this quality filter.");
            return;
        }
        ImGui.TextDisabled($"{listings.Count} returned listings · sorted by unit price");
        DrawMarketListings(listings, scope.Id == MarketScope.CrossDcId, _mbSelectedItemId, service.GetItemName(_mbSelectedItemId));
    }

    private static string MarketAge(DateTimeOffset? timestamp)
    {
        if (timestamp == null) return "unavailable";
        var age = DateTimeOffset.UtcNow - timestamp.Value;
        return age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}m ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours}h ago" : $"{(int)age.TotalDays}d ago";
    }

    private void DrawMarketListings(IReadOnlyList<MarketListing> listings, bool showDc, uint itemId, string itemName)
    {
        var flags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg;
        var width = Math.Max(ImGui.GetContentRegionAvail().X, VulcanUiScaling.Scaled(showDc ? 620f : 540f));
        if (!ImGui.BeginTable("##marketListings", showDc ? 6 : 5, flags, new Vector2(width, 0))) return;
        ImGui.TableSetupColumn("Quality");
        ImGui.TableSetupColumn("Unit price");
        ImGui.TableSetupColumn("Qty");
        ImGui.TableSetupColumn("Stack total");
        ImGui.TableSetupColumn("World");
        if (showDc) ImGui.TableSetupColumn("DC");
        ImGui.TableHeadersRow();
        var rowHeight = VulcanUiScaling.Scaled(24f);
        var cellTextOffset = Math.Max(0f,
            (rowHeight - ImGui.GetTextLineHeight() - 2f * ImGui.GetStyle().CellPadding.Y) * 0.5f);
        var index = 0;
        foreach (var listing in listings)
        {
            using var rowId = ImRaii.PushId($"listing{index++}");
            ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
            ImGui.TableSetColumnIndex(0);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cellTextOffset);
            if (ImGui.Selectable($"{(listing.IsHq ? "HQ" : "NQ")}##listingRow", false, ImGuiSelectableFlags.SpanAllColumns))
                ImGui.OpenPopup("##listingTravel");
            if (ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right))
                ImGui.OpenPopup("##listingTravel");
            if (ImGui.IsPopupOpen("##listingTravel"))
            {
                var viewport = ImGui.GetMainViewport();
                var popupMax = Vector2.Min(VulcanUiScaling.Scaled(420f, 360f), viewport.WorkSize);
                var mouse = ImGui.GetMousePos();
                var min = viewport.WorkPos;
                var max = viewport.WorkPos + viewport.WorkSize - popupMax;
                var popupPosition = new Vector2(Math.Clamp(mouse.X, min.X, Math.Max(min.X, max.X)),
                    Math.Clamp(mouse.Y, min.Y, Math.Max(min.Y, max.Y)));
                ImGui.SetNextWindowPos(popupPosition, ImGuiCond.Appearing);
                ImGui.SetNextWindowSizeConstraints(Vector2.Zero, popupMax);
            }
            if (ImGui.BeginPopup("##listingTravel"))
            {
                if (ImGui.IsWindowAppearing())
                {
                    _mbTravelMenuWorld = listing.WorldName;
                    _mbTravelMenuDestination = GatherBuddy.MarketboardTravel?.ResolveDestination(listing, itemId, itemName, out _mbTravelMenuError);
                    if (GatherBuddy.MarketboardTravel == null) _mbTravelMenuError = "Travel integration unavailable.";
                }
                ImGui.TextUnformatted($"{_mbTravelMenuDestination?.ItemName ?? itemName} · {_mbTravelMenuWorld}");
                ImGui.Separator();
                var integration = GatherBuddy.MarketboardTravel;
                var reason = _mbTravelMenuError;
                var allowed = integration != null && _mbTravelMenuDestination != null
                    && integration.Coordinator.CanStart(_mbTravelMenuDestination, out reason);
                using (ImRaii.Disabled(!allowed))
                {
                    var sameWorld = _mbTravelMenuDestination?.WorldId == Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId;
                    if (ImGui.MenuItem($"{(sameWorld ? "Go" : "Travel")} to marketboard on {_mbTravelMenuWorld}"))
                    {
                        if (integration != null && _mbTravelMenuDestination is { } destination)
                        {
                            var previousRequest = integration.Coordinator.RequestId;
                            if (!integration.Start(destination, out var startError) && integration.Coordinator.RequestId == previousRequest)
                                Plugin.Communicator.PrintError(startError); // Preflight failure has no request notification.
                        }
                    }
                }
                if (!allowed) ImGui.TextWrapped(reason);
                var purchaseSettings = GatherBuddy.Config.AutomaticMarketboardPurchases;
                var purchaseAllowed = allowed && purchaseSettings.Enabled && listing.Quantity > 0
                    && listing.PricePerUnit > 0 && _mbTravelMenuDestination != null;
                using (ImRaii.Disabled(!purchaseAllowed))
                {
                    if (ImGui.MenuItem("Travel and purchase"))
                    {
                        if (integration != null && _mbTravelMenuDestination is { } destination)
                        {
                            var priceMultiplier = (ulong)(100 + purchaseSettings.AllowedPriceOveragePercent);
                            var maxUnitPrice = Math.Min(uint.MaxValue,
                                (ulong)listing.PricePerUnit * priceMultiplier / 100);
                            var authorization = new MarketboardPurchaseAuthorization(
                                checked((uint)listing.Quantity), checked((uint)maxUnitPrice),
                                purchaseSettings.GilCapPerShortage) { Announce = true };
                            var purchaseDestination = destination with { PurchaseAuthorization = authorization };
                            if (!_marketboardPurchaseCapture.ArmGuidedTravelTrace(purchaseDestination))
                            {
                                Plugin.Communicator.PrintError(_marketboardPurchaseCapture.Status);
                            }
                            else if (!integration.StartPurchaseReview(purchaseDestination, out var startError))
                            {
                                _marketboardPurchaseCapture.StopGuidedTravelTrace("Travel start rejected: " + startError);
                                Plugin.Communicator.PrintError(startError);
                            }
                        }
                    }
                }
                if (!purchaseSettings.Enabled && ImGui.IsItemHovered())
                    ImGui.SetTooltip("Enable automatic Market Board purchases under Vulcan > Settings > Material acquisition.");
                if (ImGui.MenuItem("Copy world name")) ImGui.SetClipboardText(_mbTravelMenuWorld);
                ImGui.Separator();
                var currentDc = Dalamud.Objects.LocalPlayer?.CurrentWorld.ValueNullable?.DataCenter.ValueNullable?.Name.ExtractText();
                if (_mbTravelMenuDestination is { } target && currentDc != target.DataCenter)
                    ImGui.TextDisabled("Cross-DC: logout/login and queues may apply");
                ImGui.EndPopup();
            }
            ImGui.TableSetColumnIndex(1); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cellTextOffset); ImGui.Text($"{listing.PricePerUnit:N0} gil");
            ImGui.TableSetColumnIndex(2); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cellTextOffset); ImGui.Text($"{listing.Quantity:N0}");
            ImGui.TableSetColumnIndex(3); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cellTextOffset); ImGui.Text($"{listing.StackTotal:N0} gil");
            ImGui.TableSetColumnIndex(4); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cellTextOffset); ImGui.TextUnformatted(listing.WorldName);
            if (showDc)
            {
                ImGui.TableSetColumnIndex(5);
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cellTextOffset);
                ImGui.TextUnformatted(listing.DataCenter);
            }
        }
        ImGui.EndTable();
    }

    private bool _cancelMarketAbortLifestream;

    /// <summary>Cancel whatever holds the Market Board: a standalone purchase, its travel, or a stale guided trace.</summary>
    private void DrawMarketboardCancel()
    {
        var travel = GatherBuddy.MarketboardTravel;
        var blocking = travel?.Coordinator.BlocksAutomation == true || travel?.HasStandalonePurchase == true
            || _marketboardPurchaseCapture.GuidedTraceActive;
        if (!blocking) return;
        var queueOwned = travel?.IsCraftingOwnedTravel == true;
        using (ImRaii.Disabled(queueOwned))
        {
            if (ImGui.SmallButton("Cancel Market Board run##marketCancelRun")) ImGui.OpenPopup("##confirmMarketCancelRun");
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(queueOwned
                ? "The Vulcan queue owns this purchase. Stop the queue; that also ends its Market Board run."
                : travel?.ConflictReason is { } conflict ? $"Currently blocking: {conflict}" : "Cancel the Market Board purchase and its travel.");

        using var popup = ImRaii.Popup("##confirmMarketCancelRun");
        if (!popup) return;
        ImGui.TextUnformatted("Cancel the Market Board run?");
        ImGui.TextDisabled("A stack already submitted still settles and is recorded.");
        ImGui.Checkbox("Also abort Lifestream travel##marketCancelLifestream", ref _cancelMarketAbortLifestream);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("A world visit already underway can't be cut short; you may stay on the destination or a transit world.");
        if (ImGui.Button("Cancel run##confirmMarketCancelRun"))
        {
            CancelMarketboardRun(_cancelMarketAbortLifestream);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep##keepMarketCancelRun")) ImGui.CloseCurrentPopup();
    }

    private void CancelMarketboardRun(bool abortLifestream)
    {
        var travel = GatherBuddy.MarketboardTravel;
        travel?.CancelStandalonePurchase();
        if (travel?.Coordinator.BlocksAutomation == true) travel.StopFollowup();
        _marketboardPurchaseCapture.StopGuidedTraceBeforeSubmission("Market Board run cancelled from the Market Board tab.");
        if (abortLifestream && Plugin.Lifestream.Enabled && Plugin.Lifestream.IsBusy())
            Plugin.Lifestream.Abort();
        GatherBuddy.Log.Information($"[Marketboard] Run cancelled from the Market Board tab (Lifestream abort: {abortLifestream}).");
        Plugin.Communicator.Print("Market Board run cancelled. Automation resumes once travel settles.");
    }

    private void DrawMarketTravelStatus()
    {
        if (GatherBuddy.MarketboardTravel is not { } travel || travel.Coordinator.State == MarketTravelState.Idle) return;
        var coordinator = travel.Coordinator;
        if (!string.IsNullOrEmpty(travel.PurchaseReviewStatus))
            ImGui.TextWrapped($"Purchase · {travel.PurchaseReviewStatus}");
        ImGui.TextWrapped($"Travel · {coordinator.Destination?.WorldName}: {coordinator.Status}");
        if (coordinator.State == MarketTravelState.Failed) ImGui.TextWrapped($"Failed stage: {coordinator.FailedStage}");
        if (coordinator.State == MarketTravelState.Failed && coordinator.LastObservation is { ContentId: not 0 } observed)
            ImGui.TextWrapped($"Last observed character: {observed.ContentId}; world ID: {observed.WorldId}.");
        if (!coordinator.BlocksAutomation) return;
        using (ImRaii.Disabled(coordinator.State == MarketTravelState.StoppingFollowup))
        {
            if (ImGui.SmallButton("Stop follow-up##marketStopTravel")) travel.StopFollowup();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Prevents further travel stages. Submitted Lifestream travel may continue; it is never aborted here. Automation remains blocked until it settles.");
        if (coordinator.State == MarketTravelState.Failed)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Recover travel##marketRecoverTravel") && !travel.Recover())
                Plugin.Communicator.PrintError("Wait for the original character, Lifestream idle, no conflicting automation, and 500 ms stable readiness before recovery.");
        }
    }

}
