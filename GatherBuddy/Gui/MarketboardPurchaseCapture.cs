using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Events;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;
using GatherBuddy.SeFunctions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;
using NativeCallback = global::GatherBuddy.Automation.Callback;

namespace GatherBuddy.Gui;

/// <summary>Captures and explicitly approves one Market Board purchase; guided review may open a live offer.</summary>
internal sealed partial class MarketboardPurchaseCapture : IDisposable
{
    private static readonly string[] LifecycleEvents =
        ["PostSetup", "PostShow", "PreFinalize", "PostHide", "PostReceiveEvent"];
    private static readonly InventoryType[] PurchaseInventories =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];
    private readonly List<string> _trace = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _armed;
    private bool _manualListingCapture;
    private bool _guidedTravelTrace;
    private bool _sawPurchaseUi;
    private bool _promptVisible;
    private bool _promptWasCaptured;
    private bool _automaticPromptReady;
    private bool _resultsCloseReported;
    private bool _requestSeen;
    private bool _disposed;
    private ulong _contentId;
    private uint _worldId;
    private uint _selectedItemId;
    private ulong _selectedListingId;
    private int _selectedListingRow = -1;
    private int _automaticOfferRow = -1;
    private uint _selectedQuantity;
    private uint _selectedUnitPrice;
    private uint _selectedTax;
    private bool _selectedHq;
    private string _capturedPrompt = string.Empty;
    private int _maxOneShotSpend;
    private bool _approveOneShot;
    private bool _oneShotSubmitted;
    private bool _nativePurchaseSent;
    private MarketboardPurchaseAuthorization? _automaticPurchaseAuthorization;
    private bool _requestMatchesSelected = true;
    private uint _requiredItemId;
    private uint _requiredWorldId;
    private bool? _requiredHq;
    private string _requiredItemName = string.Empty;
    private uint _baselineGil;
    private uint _baselineItemCount;
    private uint _receiptQuantity;
    private uint _requestedItemId;
    private uint _requestedQuantity;
    private uint _expectedTotal;
    private uint _receiptItemId;
    private bool _baselineCaptured;
    private bool _receiptSeen;
    private MarketboardPurchaseSettlement? _purchaseSettlement;
    private bool _refreshingPurchase;
    private double _deadline;
    private string _status = "Idle";
    private ulong _manualContentId;
    private uint _manualWorldId;
    private ulong _guidedContentId;
    private uint _guidedWorldId;
    private string _guidedDestination = string.Empty;
    private string _guidedLastSnapshot = string.Empty;
    private double _guidedNextSnapshotAt;
    private bool _guidedAwaitingPlayer;
    private Guid _guidedPurchaseOperationId;
    private ulong _lastSettledCraftingListingId;
    private MarketboardPurchaseAttempt? _lastGuidedPurchaseAttempt;
    private int _debugFastSearchRow;

    public MarketboardPurchaseCapture()
    {
        Dalamud.MarketBoard.PurchaseRequested += OnPurchaseRequested;
        Dalamud.MarketBoard.ItemPurchased += OnItemPurchased;
    }

    public string Status => _status;
    internal bool Available => !_armed && !_manualListingCapture && !_guidedTravelTrace;
    public Guid GuidedPurchaseOperationId => _guidedPurchaseOperationId;

    public string? ActivePurchaseStatus(Guid operationId)
        => _armed && _guidedPurchaseOperationId == operationId ? _status : null;

    public bool TryTakeGuidedPurchaseAttempt(Guid operationId, out MarketboardPurchaseAttempt attempt)
    {
        if (_lastGuidedPurchaseAttempt is { } ready && ready.OperationId == operationId)
        {
            attempt = ready;
            _lastGuidedPurchaseAttempt = null;
            return true;
        }
        attempt = null!;
        return false;
    }

    public void Draw()
    {
        ImGui.Separator();
        ImGui.Text("Market Board purchase test");
        ImGui.TextWrapped("Guided review opens the cheapest matching live offer. Purchase still requires explicit gil-cap approval; no retries.");
        if (_requiredItemId != 0)
            ImGui.Text($"Guided target: {_requiredItemName} ({_requiredItemId}) · world {_requiredWorldId} · {(_requiredHq == true ? "HQ" : "NQ")}");
        DrawFastItemSearchSelectTest();
        DrawSellerListCapture();
        DrawOneShotApproval();
        if (GatherBuddy.MarketboardTravel?.HasStandalonePurchase == true)
        {
            ImGui.TextDisabled("Purchase capture is owned by the active command or IPC request.");
        }
        else if (_armed)
        {
            if (ImGui.Button("Stop capture"))
            {
                var uncertain = _requestSeen || _nativePurchaseSent;
                Add(uncertain
                    ? "Capture stopped. Submitted purchase outcome may be unverified."
                    : "Capture stopped; no purchase request observed.");
                _status = uncertain ? "Stopped; outcome unverified" : "Stopped; no request observed";
                if (_automaticPurchaseAuthorization != null)
                    RecordGuidedPurchaseAttempt(false, !uncertain, _selectedItemId, 0, 0, _status);
                EndCapture();
            }
        }
        else if (_manualListingCapture)
        {
            if (ImGui.Button("Stop listing-open capture"))
            {
                Add("Manual listing-open capture stopped.");
                _manualListingCapture = false;
                StopObserving();
                _status = "Manual listing-open capture stopped";
            }
        }
        else if (_guidedTravelTrace)
        {
            if (ImGui.Button("Stop guided travel trace"))
                ReportGuidedReviewFailure("Guided travel trace stopped manually.");
        }
        else
        {
            if (ImGui.Button("Capture next manual purchase"))
                ArmCapture();
            ImGui.SameLine();
            if (ImGui.Button("Capture manual listing open"))
                ArmManualListingCapture();
        }

        ImGui.Text($"Status: {_status}");
        if (ImGui.Button("Copy trace") && _trace.Count > 0)
            ImGui.SetClipboardText(string.Join(Environment.NewLine, _trace));
        ImGui.SameLine();
        if (ImGui.Button("Clear trace") && !_armed && !_manualListingCapture && !_guidedTravelTrace)
        {
            _trace.Clear();
            _status = "Idle";
        }

        foreach (var line in _trace)
            ImGui.BulletText(line);
    }

    internal ulong LastSettledCraftingListingId => _lastSettledCraftingListingId;

    internal bool GuidedTraceActive => _guidedTravelTrace;

    /// <summary>
    /// Ends the guided trace when its run is stopped or cancelled, so a stale trace can't block the next purchase.
    /// A submitted purchase is left to settle normally; it is never reported as failed.
    /// </summary>
    internal bool StopGuidedTraceBeforeSubmission(string reason)
        => _guidedTravelTrace && !_requestSeen && !_nativePurchaseSent && ReportGuidedReviewFailure(reason);

    internal bool ReportGuidedReviewFailure(string reason, uint congestedWorldId = 0)
    {
        if (!_guidedTravelTrace || _guidedPurchaseOperationId == Guid.Empty) return false;
        StopGuidedTravelTrace(reason);
        RecordGuidedPurchaseAttempt(false, true, 0, 0, 0, reason, congestedWorldId: congestedWorldId);
        return true;
    }

    public void ArmPendingGuidedReview()
    {
        if (GatherBuddy.MarketboardTravel is not { } travel || !travel.TryTakePurchaseReview(out var destination))
            return;
        // A cancelled or timed-out authorization must never arm a late review.
        if (!_guidedTravelTrace) return;

        if (ArmGuidedReview(destination, out var checkingAlternatives))
        {
            GatherBuddy.Log.Debug("[Market Board capture] Authorized stack found; checking exact quantity, price ceiling, gil, and receipt.");
            if (destination.PurchaseAuthorization?.Announce == true)
                Communicator.Print($"Market Board purchase started: {destination.PurchaseAuthorization.Quantity:N0}x {destination.ItemName} on {destination.WorldName}.");
        }
        else if (!checkingAlternatives)
            Communicator.PrintError("Market Board purchase review could not continue: " + _status);
    }

    private bool ArmGuidedReview(MarketTravelDestination destination, out bool checkingAlternatives)
    {
        checkingAlternatives = false;
        var preserveTrace = _guidedTravelTrace;
        if (preserveTrace)
        {
            Add("Seller results verified; handing guided trace over to purchase capture.");
            _guidedTravelTrace = false;
            StopObserving();
        }
        if (!ArmCapture(destination.ItemId, destination.WorldId, destination.IsHq, preserveTrace))
        {
            if (preserveTrace) RecordGuidedPurchaseAttempt(false, true, destination.ItemId, 0, 0, _status);
            return false;
        }
        _requiredItemName = destination.ItemName;
        _automaticPurchaseAuthorization = destination.PurchaseAuthorization;
        try
        {
            if (!TryOpenCheapestLiveOffer(destination, out var reason, out var replacementOffers))
            {
                Add("Could not open cheapest live offer: " + reason);
                // Only a crafting no-match supplies a live snapshot for replanning.
                checkingAlternatives = replacementOffers != null;
                _status = checkingAlternatives ? $"{reason} Checking alternatives." : reason;
                RecordGuidedPurchaseAttempt(false, true, 0, 0, 0, reason, replacementOffers);
                EndCapture();
                return false;
            }
        }
        catch (Exception ex)
        {
            _status = $"Cheapest-offer selection failed safely: {ex.GetBaseException().Message}";
            Add(_status);
            RecordGuidedPurchaseAttempt(false, true, 0, 0, 0, _status);
            EndCapture();
            return false;
        }
        return true;
    }

    private bool ArmCapture(uint requiredItemId = 0, uint requiredWorldId = 0, bool? requiredHq = null, bool preserveTrace = false)
    {
        if (_manualListingCapture || _guidedTravelTrace)
        {
            _status = "Stop the active diagnostic capture before arming purchase capture.";
            return false;
        }
        if (!IsMarketBoardOpen())
        {
            _status = "Open the Market Board results first.";
            return false;
        }
        var player = Dalamud.Objects.LocalPlayer;
        if (player == null || (requiredWorldId != 0 && player.CurrentWorld.RowId != requiredWorldId))
        {
            _status = "Market Board is not open on the requested destination world.";
            return false;
        }

        if (!preserveTrace) _trace.Clear();
        _sawPurchaseUi = false;
        _requestSeen = false;
        _purchaseSettlement = null;
        _selectedItemId = 0;
        _selectedListingId = 0;
        _selectedListingRow = -1;
        _automaticOfferRow = -1;
        _selectedQuantity = _selectedUnitPrice = _selectedTax = 0;
        _capturedPrompt = string.Empty;
        _approveOneShot = false;
        _oneShotSubmitted = false;
        _nativePurchaseSent = false;
        _automaticPurchaseAuthorization = null;
        _requestMatchesSelected = true;
        _maxOneShotSpend = 0;
        _promptVisible = false;
        _promptWasCaptured = false;
        _automaticPromptReady = false;
        _baselineCaptured = false;
        _receiptSeen = false;
        _requiredItemId = requiredItemId;
        _requiredWorldId = requiredWorldId;
        _requiredHq = requiredHq;
        _requiredItemName = string.Empty;
        _armed = true;
        _contentId = Dalamud.PlayerState.ContentId;
        _worldId = player.CurrentWorld.RowId;
        _deadline = _clock.Elapsed.TotalSeconds + 120;
        _status = "Armed";
        Add(requiredItemId == 0
            ? $"Capture armed; world={_worldId}; board={GetVisibleAddons()}."
            : $"Guided purchase review armed; item={requiredItemId}, world={requiredWorldId}, quality={(requiredHq == true ? "HQ" : "NQ")}.");
        StartObserving();
        return true;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (_guidedTravelTrace)
        {
            var now = _clock.Elapsed.TotalSeconds;
            var contentId = Dalamud.PlayerState.ContentId;
            var player = Dalamud.Objects.LocalPlayer;
            if (contentId != 0 && contentId != _guidedContentId)
            {
                Add($"Different character logged in during guided travel trace; expected content={_guidedContentId}, observed={contentId}.");
                ReportGuidedReviewFailure("A different character logged in before purchase review.");
                _status = "Guided travel trace ended (character changed)";
                return;
            }

            if (contentId == 0 || player == null)
            {
                if (!_guidedAwaitingPlayer)
                    Add("Player temporarily unavailable during travel/logout; guided trace remains armed.");
                _guidedAwaitingPlayer = true;
                if (now > _deadline && GatherBuddy.MarketboardTravel?.DeferTimedOutPurchaseReview() != true)
                {
                    ReportGuidedReviewFailure("Guided travel trace reached its deadline.");
                    _status = "Guided travel trace timed out";
                }
                return;
            }

            if (_guidedAwaitingPlayer)
            {
                Add($"Player returned after travel transition; content={contentId}, world={player.CurrentWorld.RowId}.");
                _guidedAwaitingPlayer = false;
            }

            var world = player.CurrentWorld.RowId;
            if (world != _guidedWorldId)
            {
                Add($"Guided travel world transition: {_guidedWorldId} -> {world}.");
                _guidedWorldId = world;
            }

            if (now >= _guidedNextSnapshotAt)
            {
                _guidedNextSnapshotAt = now + 0.5;
                var snapshot = AddManualSearchSnapshot(string.Empty, addToTrace: false);
                if (!string.Equals(snapshot, _guidedLastSnapshot, StringComparison.Ordinal))
                {
                    _guidedLastSnapshot = snapshot;
                    Add($"Guided UI state: {snapshot}");
                }
            }

            if (now > _deadline)
            {
                if (GatherBuddy.MarketboardTravel?.DeferTimedOutPurchaseReview() == true) return;
                ReportGuidedReviewFailure("Guided travel trace reached its deadline.");
                _status = "Guided travel trace timed out";
                return;
            }

            ArmPendingGuidedReview();
            return;
        }
        if (_manualListingCapture)
        {
            if (Dalamud.PlayerState.ContentId != _manualContentId
                || Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId != _manualWorldId)
            {
                Add("Character/world changed; manual listing-open capture ended.");
                _manualListingCapture = false;
                StopObserving();
                _status = "Manual listing-open capture ended (context changed)";
            }
            else if (_clock.Elapsed.TotalSeconds > _deadline)
            {
                Add("Manual listing-open capture timed out.");
                _manualListingCapture = false;
                StopObserving();
                _status = "Manual listing-open capture timed out";
            }
            return;
        }
        if (!_armed) return;
        if (Dalamud.PlayerState.ContentId != _contentId || Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId != _worldId)
        {
            Add("Character/world changed; capture ended.");
            _status = _requestSeen || _nativePurchaseSent ? "Context changed; outcome unverified" : "Context changed";
            if (_automaticPurchaseAuthorization != null)
                RecordGuidedPurchaseAttempt(false, !_requestSeen && !_nativePurchaseSent, _selectedItemId, 0, 0, _status);
            EndCapture();
            return;
        }

        if (!IsMarketBoardOpen() && !_requestSeen && !_nativePurchaseSent)
        {
            Add("Market Board closed before an observed purchase request.");
            _status = _sawPurchaseUi ? "Closed without observed submission" : "Board closed; no request observed";
            if (_automaticPurchaseAuthorization != null)
                RecordGuidedPurchaseAttempt(false, true, _selectedItemId, 0, 0, _status);
            EndCapture();
            return;
        }

        if (_automaticPurchaseAuthorization != null && _automaticPromptReady
            && _promptVisible && _promptWasCaptured && !_oneShotSubmitted)
        {
            SubmitAuthorizedAutomaticPurchase();
            return;
        }

        if (_requestSeen && _automaticPurchaseAuthorization != null)
        {
            TickGuidedSettlement();
            return;
        }

        if (_clock.Elapsed.TotalSeconds > _deadline)
        {
            if (_receiptSeen)
            {
                RecordSettlement("Settlement window elapsed.");
                if (_status != "Receipt and inventory/gil changes match")
                    _status = "Receipt observed; settlement uncertain";
                EndCapture();
            }
            else
            {
                Add(_nativePurchaseSent || _requestSeen ? "Settlement timeout; outcome uncertain." : "Capture timed out.");
                _status = _nativePurchaseSent || _requestSeen ? "Uncertain (timeout)" : "Timed out";
                if (_automaticPurchaseAuthorization != null)
                    RecordGuidedPurchaseAttempt(false, !_nativePurchaseSent && !_requestSeen, _selectedItemId, 0, 0, _status);
                EndCapture();
            }
        }
    }

    private void StartObserving()
    {
        Dalamud.Framework.Update += OnFrameworkUpdate;
        Dalamud.ToastGui.ErrorToast += OnErrorToast;
        foreach (var eventName in LifecycleEvents)
            if (Enum.TryParse<AddonEvent>(eventName, out var eventType))
                Dalamud.AddonLifecycle.RegisterListener(eventType, OnAddonLifecycle);
    }

    private void StopObserving()
    {
        Dalamud.Framework.Update -= OnFrameworkUpdate;
        Dalamud.ToastGui.ErrorToast -= OnErrorToast;
        Dalamud.AddonLifecycle.UnregisterListener(OnAddonLifecycle);
    }

    private void EndCapture()
    {
        if (_refreshingPurchase)
        {
            _refreshingPurchase = false;
            GatherBuddy.MarketboardTravel?.EndRejectedListingRefresh();
        }
        _armed = false;
        StopObserving();
    }

    private void OnAddonLifecycle(AddonEvent eventType, AddonArgs args)
    {
        if (_guidedTravelTrace)
        {
            CaptureGuidedTravelLifecycle(eventType, args);
            return;
        }
        if (_manualListingCapture)
        {
            CaptureManualListingLifecycle(eventType, args);
            return;
        }
        if (!_armed) return;
        var name = args.AddonName;
        if (string.Equals(name, "ItemSearchResult", StringComparison.Ordinal)
            || string.Equals(name, "ItemSearch", StringComparison.Ordinal)
            || name.Contains("Select", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Purchase", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Confirm", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Dialog", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Yesno", StringComparison.OrdinalIgnoreCase))
        {
            if (eventType == AddonEvent.PostReceiveEvent && args is AddonReceiveEventArgs eventArgs
                && eventArgs.AtkEventType is not (AddonEventType.ListItemClick or AddonEventType.ButtonClick))
                return;

            var detail = args is AddonReceiveEventArgs receive
                ? $" (event={receive.AtkEventType}, param={receive.EventParam})"
                : string.Empty;
            Add($"Addon lifecycle: {name} {eventType}{detail}.");
            if (!_requestSeen && name == "ItemSearchResult" && args is AddonReceiveEventArgs resultEvent
                && resultEvent.AtkEventType == AddonEventType.ListItemClick)
            {
                var automaticRow = _automaticOfferRow;
                _automaticOfferRow = -1;
                CaptureSelectedListing($"click param={resultEvent.EventParam}",
                    automaticRow >= 0 ? automaticRow : null);
            }

            if (name == "ItemSearchResult" && eventType is AddonEvent.PostSetup or AddonEvent.PostShow)
            {
                _resultsCloseReported = false;
                _status = "Listing results opened; select and close manually";
            }
            if (name == "SelectYesno" && eventType is AddonEvent.PostSetup or AddonEvent.PostShow)
            {
                if (!_promptVisible) _promptWasCaptured = false;
                _promptVisible = true;
                CapturePrompt(args.Addon);
                CaptureBaseline();
                if (eventType == AddonEvent.PostSetup && _automaticPurchaseAuthorization != null)
                    _automaticPromptReady = true;
            }
            if (name == "SelectYesno" && args is AddonReceiveEventArgs yesNoEvent
                && yesNoEvent.AtkEventType == AddonEventType.ButtonClick)
                Add(yesNoEvent.EventParam switch
                {
                    0 => "Confirmation button click param=0; observed OK.",
                    1 => "Confirmation button click param=1; observed Cancel.",
                    _ => $"Confirmation button click param={yesNoEvent.EventParam}; meaning not mapped.",
                });
            if (name == "SelectYesno" && eventType == AddonEvent.PostHide)
            {
                _promptVisible = false;
                Add("Confirmation dialog closed.");
            }

            if (name.Contains("Select", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Purchase", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Confirm", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Yesno", StringComparison.OrdinalIgnoreCase))
                _sawPurchaseUi = true;
            if (name == "ItemSearchResult" && eventType is AddonEvent.PreFinalize or AddonEvent.PostHide
                && !_resultsCloseReported)
            {
                _resultsCloseReported = true;
                _status = _requestSeen ? "Results closed; waiting for receipt" : "Results closed; no purchase request observed";
                if (!_requestSeen) Add("Market Board listing results closed without an observed purchase request.");
            }
        }
    }

    public bool ArmGuidedTravelTrace(MarketTravelDestination destination)
    {
        if (_armed || _manualListingCapture || _guidedTravelTrace)
        {
            _status = "Another Market Board capture is already active.";
            return false;
        }
        var player = Dalamud.Objects.LocalPlayer;
        if (player == null)
        {
            _status = "Player unavailable; guided travel trace not started.";
            return false;
        }

        _trace.Clear();
        _guidedContentId = Dalamud.PlayerState.ContentId;
        _guidedPurchaseOperationId = Guid.NewGuid();
        _lastGuidedPurchaseAttempt = null;
        _guidedWorldId = player.CurrentWorld.RowId;
        var purchase = destination.PurchaseAuthorization;
        _guidedDestination = $"{destination.ItemName} ({destination.ItemId}), {destination.WorldName} ({destination.WorldId}), " +
            $"{(destination.IsHq ? "HQ" : "NQ")}" +
            (purchase == null ? string.Empty : $", authorized qty={purchase.Quantity}, " +
                (purchase.MaximumStackTotal is { } total ? $"max total={total}" : $"max unit={purchase.MaximumUnitPrice}") +
                $", gil cap={purchase.GilCap?.ToString() ?? "available balance"}");
        _guidedNextSnapshotAt = _clock.Elapsed.TotalSeconds;
        _guidedAwaitingPlayer = false;
        _deadline = _clock.Elapsed.TotalSeconds + (GatherBuddy.MarketboardTravel?.HasStandalonePurchase == true ? 1320 : 300);
        _guidedTravelTrace = true;
        _status = purchase == null
            ? "Guided travel diagnostic active; no purchase authorization."
            : "Travel-and-purchase authorization recorded; live offer must still qualify.";
        Add($"Guided travel trace armed before travel; target={_guidedDestination}; content={_guidedContentId}; world={_guidedWorldId}. " +
            (purchase == null ? "Diagnostic only; no purchase input." : "One stack authorized; no purchase submitted before live offer validation."));
        _guidedLastSnapshot = AddManualSearchSnapshot("Pre-travel state", addToTrace: false);
        Add($"Pre-travel state: {_guidedLastSnapshot}");
        StartObserving();
        return true;
    }

    public void StopGuidedTravelTrace(string? reason)
    {
        if (!_guidedTravelTrace) return;
        if (!string.IsNullOrWhiteSpace(reason)) Add(reason);
        _guidedTravelTrace = false;
        _guidedAwaitingPlayer = false;
        StopObserving();
        _status = "Guided travel trace stopped";
    }

    private void CaptureGuidedTravelLifecycle(AddonEvent eventType, AddonArgs args)
    {
        var name = args.AddonName;
        if (name is not ("ItemSearch" or "ItemSearchResult" or "SelectYesno")) return;
        if (eventType == AddonEvent.PostReceiveEvent
            && args is AddonReceiveEventArgs receive
            && receive.AtkEventType is not (AddonEventType.ListItemClick or AddonEventType.ButtonClick))
            return;

        var detail = args is AddonReceiveEventArgs eventArgs
            ? $" event={eventArgs.AtkEventType}, param={eventArgs.EventParam}"
            : string.Empty;
        Add($"Guided addon event: {name} {eventType}{detail}.");

        if ((name is "ItemSearch" or "ItemSearchResult")
            && (eventType is AddonEvent.PostSetup or AddonEvent.PostShow or AddonEvent.PostHide
                or AddonEvent.PreFinalize or AddonEvent.PostReceiveEvent))
        {
            var snapshot = AddManualSearchSnapshot($"{name} {eventType}", addToTrace: false);
            Add($"Guided UI state: {snapshot}");
        }

        if (name == "SelectYesno" && eventType is AddonEvent.PostSetup or AddonEvent.PostShow)
            Add("Native purchase confirmation appeared during guided trace; no approval was sent.");
    }

    private unsafe void DrawFastItemSearchSelectTest()
    {
        ImGui.Separator();
        ImGui.Text("Fast Item Search callback test");
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearch>("ItemSearch", out var search)
            || search == null || !search->IsVisible || search->ResultsList == null)
        {
            ImGui.TextDisabled("Open Market Board Fast Item Search and run a search first.");
            return;
        }

        var list = search->ResultsList;
        var count = Math.Clamp(list->GetItemCount(), 0, 20);
        if (count == 0)
        {
            ImGui.TextDisabled("Waiting for search rows.");
            return;
        }

        _debugFastSearchRow = Math.Clamp(_debugFastSearchRow, 0, count - 1);
        ImGui.SetNextItemWidth(90f);
        ImGui.InputInt("Row index##fastSearchSelect", ref _debugFastSearchRow);
        _debugFastSearchRow = Math.Clamp(_debugFastSearchRow, 0, count - 1);

        var renderer = list->GetItemRenderer(_debugFastSearchRow);
        var rowText = renderer == null ? "<renderer unavailable>" : string.Join("|", ReadRendererText(renderer));
        ImGui.TextDisabled($"Selected row {_debugFastSearchRow}/{count - 1}: {rowText}");

        using (ImRaii.Disabled(_armed || _guidedTravelTrace || GatherBuddy.MarketboardTravel?.HasStandalonePurchase == true))
        {
            if (ImGui.Button("Fire ItemSearch callback (5, row)"))
                TryFireFastSearchRowCallback(_debugFastSearchRow);
        }
    }

    private unsafe void TryFireFastSearchRowCallback(int row)
    {
        if (!_manualListingCapture && !ArmManualListingCapture()) return;
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearch>("ItemSearch", out var search)
            || search == null || !search->IsVisible || search->ResultsList == null)
        {
            Add("ItemSearch callback test rejected: Fast Item Search list is unavailable.");
            _status = "ItemSearch callback test failed";
            return;
        }

        var list = search->ResultsList;
        var count = Math.Clamp(list->GetItemCount(), 0, 20);
        if (row < 0 || row >= count)
        {
            Add($"ItemSearch callback test rejected: row={row}, rowCount={count}.");
            _status = "ItemSearch callback test failed";
            return;
        }

        var renderer = list->GetItemRenderer(row);
        if (renderer == null || renderer->ListItemIndex != row)
        {
            Add($"ItemSearch callback test rejected: renderer mismatch for row={row}, rendererRow={(renderer == null ? -1 : renderer->ListItemIndex)}.");
            _status = "ItemSearch callback test failed";
            return;
        }

        var info = InfoModule.Instance();
        var catalogProxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.CatalogSearch);
        var catalog = (InfoProxyCatalogSearch*)catalogProxy;
        var itemProxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch);
        var itemSearch = (InfoProxyItemSearch*)itemProxy;
        var query = catalog == null ? "<unavailable>" : catalog->Query.ToString().Trim();
        var itemId = itemSearch == null ? 0 : itemSearch->SearchItemId;
        var catalogItemId = catalog != null && row < Math.Min((int)catalog->EntryCount, 20)
            ? ((InfoProxyCatalogSearch.Entry*)((byte*)catalog + 0x90))[row].ItemId
            : 0;
        var rowText = string.Join("|", ReadRendererText(renderer));
        var selectedBefore = list->SelectedItemIndex;
        var hoveredBefore = list->HoveredItemIndex;

        Add($"ItemSearch callback BEFORE: query=\"{query}\", searchItemId={itemId}, row={row}, " +
            $"rendererRow={renderer->ListItemIndex}, catalogItemId={catalogItemId}, text={rowText}, " +
            $"selected={selectedBefore}, hovered={hoveredBefore}, rowCount={count}.");
        Add($"Firing addon callback: ItemSearch values=[5,{row}], updateVisibility=true.");
        NativeCallback.Fire((AtkUnitBase*)search, true, 5, row);

        var selectedAfter = search->ResultsList == null ? -1 : search->ResultsList->SelectedItemIndex;
        var hoveredAfter = search->ResultsList == null ? -1 : search->ResultsList->HoveredItemIndex;
        Add($"ItemSearch callback AFTER call: requestedRow={row}, selected={selectedAfter}, hovered={hoveredAfter}. " +
            "Waiting for ItemSearch and ItemSearchResult lifecycle events.");
        _status = "ItemSearch callback fired; waiting for addon events";
    }

    private bool ArmManualListingCapture()
    {
        if (_armed || _manualListingCapture || _guidedTravelTrace) return false;
        if (!IsMarketBoardOpen())
        {
            _status = "Open Fast Item Search before starting listing-open capture.";
            return false;
        }

        var player = Dalamud.Objects.LocalPlayer;
        if (player == null)
        {
            _status = "Player unavailable; listing-open capture not started.";
            return false;
        }

        _trace.Clear();
        _manualContentId = Dalamud.PlayerState.ContentId;
        _manualWorldId = player.CurrentWorld.RowId;
        _deadline = _clock.Elapsed.TotalSeconds + 120;
        _manualListingCapture = true;
        _status = "Capturing manual Fast Item Search selection; click one item result.";
        Add($"Manual listing-open capture armed; content={_manualContentId}, world={_manualWorldId}. No input will be sent.");
        AddManualSearchSnapshot("Initial state");
        StartObserving();
        return true;
    }

    private void CaptureManualListingLifecycle(AddonEvent eventType, AddonArgs args)
    {
        var name = args.AddonName;
        if (name is not ("ItemSearch" or "ItemSearchResult")) return;
        if (eventType == AddonEvent.PostReceiveEvent
            && args is AddonReceiveEventArgs receive
            && receive.AtkEventType is not (AddonEventType.ListItemClick or AddonEventType.ButtonClick))
            return;

        var detail = args is AddonReceiveEventArgs eventArgs
            ? $" event={eventArgs.AtkEventType}, param={eventArgs.EventParam}"
            : string.Empty;
        Add($"Manual addon event: {name} {eventType}{detail}.");

        if (name == "ItemSearch" && eventType == AddonEvent.PostReceiveEvent
            && args is AddonReceiveEventArgs searchEvent
            && searchEvent.AtkEventType == AddonEventType.ListItemClick)
            AddManualSearchSnapshot("Fast Item Search row click");

        if (name == "ItemSearchResult" && eventType is AddonEvent.PostSetup or AddonEvent.PostShow)
        {
            AddManualSearchSnapshot("Seller-results window opened");
            _status = "Seller-results window opened; copy trace to inspect item ID and click sequence.";
        }

        if (name == "ItemSearchResult" && eventType is AddonEvent.PostHide or AddonEvent.PreFinalize)
            Add("Seller-results window closed during manual capture.");
    }

    private unsafe string AddManualSearchSnapshot(string cause, bool addToTrace = true)
    {
        var info = InfoModule.Instance();
        var catalogProxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.CatalogSearch);
        var catalog = (InfoProxyCatalogSearch*)catalogProxy;
        var itemProxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch);
        var itemSearch = (InfoProxyItemSearch*)itemProxy;
        var catalogQuery = catalog == null ? "<unavailable>" : catalog->Query.ToString().Trim();
        var searchedItem = itemSearch == null ? 0 : itemSearch->SearchItemId;
        var sellerResultsVisible = GenericHelpers.TryGetAddonByName<AddonItemSearchResult>("ItemSearchResult", out var results)
            && results != null && results->AtkUnitBase.IsVisible;
        var sellerResultsListReady = results != null && results->Results != null;
        var sellerResultsRowCount = results == null || results->Results == null
            ? 0 : Math.Clamp(results->Results->GetItemCount(), 0, 100);
        var sellerOffers = "sellerOffers=<unavailable>";
        if (itemSearch != null)
        {
            var sellerListingCount = Math.Clamp((int)itemSearch->ListingCount, 0, 100);
            var listings = (MarketBoardListing*)((byte*)itemSearch + 0x30);
            var sellerRows = new List<string>(Math.Min(sellerListingCount, 20));
            for (var i = 0; i < Math.Min(sellerListingCount, 20); i++)
            {
                var listing = listings[i];
                sellerRows.Add($"{i}:{listing.ListingId}/{listing.ItemId}/{(listing.IsHqItem ? "HQ" : "NQ")}/{listing.UnitPrice}x{listing.Quantity}/tax{listing.TotalTax}");
            }
            sellerOffers = $"sellerListings={sellerListingCount},sellerResultRows={sellerResultsRowCount}: {string.Join(";", sellerRows)}";
        }

        var rowSummary = "rows=<unavailable>";
        if (GenericHelpers.TryGetAddonByName<AddonItemSearch>("ItemSearch", out var search)
            && search != null && search->IsVisible && search->ResultsList != null)
        {
            var list = search->ResultsList;
            var count = Math.Clamp(list->GetItemCount(), 0, 20);
            var rows = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var renderer = list->GetItemRenderer(i);
                var rowId = renderer == null ? -1 : renderer->ListItemIndex;
                var texts = ReadRendererText(renderer);
                rows.Add($"{i}(renderer={rowId};text={string.Join("|", texts)})");
            }
            rowSummary = $"rows={count},selected={list->SelectedItemIndex},hovered={list->HoveredItemIndex}: " +
                string.Join("; ", rows);
        }

        var entries = "catalogItems=<unavailable>";
        if (catalog != null)
        {
            var count = Math.Clamp((int)catalog->EntryCount, 0, 20);
            var ids = (InfoProxyCatalogSearch.Entry*)((byte*)catalog + 0x90);
            entries = $"catalogItems={string.Join(",", Enumerable.Range(0, count).Select(i => ids[i].ItemId))}";
        }

        var snapshot = $"query=\"{catalogQuery}\", searchItemId={searchedItem}, sellerResultsVisible={sellerResultsVisible}, " +
            $"sellerResultsListReady={sellerResultsListReady}, {sellerOffers}, {entries}; {rowSummary}.";
        if (addToTrace)
            Add(string.IsNullOrEmpty(cause) ? snapshot : $"{cause}: {snapshot}");
        return snapshot;
    }

    private static unsafe List<string> ReadRendererText(AtkComponentListItemRenderer* renderer)
    {
        var result = new List<string>();
        if (renderer == null) return result;
        Span<nint> pending = stackalloc nint[128];
        var pendingCount = 0;
        if (renderer->RowTemplateNodeCountByte == 1 && renderer->RowTemplateNode != null)
            pending[pendingCount++] = (nint)renderer->RowTemplateNode;
        else if (renderer->RowTemplateNodeCountByte > 1 && renderer->RowTemplateNodeList != null)
        {
            for (var i = 0; i < renderer->RowTemplateNodeCountByte && pendingCount < pending.Length; i++)
                if (renderer->RowTemplateNodeList[i] != null)
                    pending[pendingCount++] = (nint)renderer->RowTemplateNodeList[i];
        }
        if (pendingCount == 0 && renderer->ComponentNode != null)
            pending[pendingCount++] = (nint)renderer->ComponentNode;
        var visited = new HashSet<nint>();
        while (pendingCount > 0 && visited.Count < pending.Length)
        {
            var node = (AtkResNode*)pending[--pendingCount];
            if (node == null || !visited.Add((nint)node)) continue;
            if (node->Type == NodeType.Text)
            {
                var text = ((AtkTextNode*)node)->NodeText.AsDalamudSeString().TextValue.Trim();
                if (!string.IsNullOrEmpty(text)) result.Add(text);
            }
            for (var child = node->ChildNode; child != null; child = child->NextSiblingNode)
                if (pendingCount < pending.Length) pending[pendingCount++] = (nint)child;
        }
        return result;
    }

    private unsafe void CapturePrompt(nint addonAddress)
    {
        if (_promptWasCaptured || addonAddress == nint.Zero) return;
        var addon = (AtkUnitBase*)addonAddress;
        var prompt = ((AddonSelectYesno*)addon)->PromptText;
        var text = prompt == null ? string.Empty : prompt->NodeText.AsDalamudSeString().TextValue;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!_promptWasCaptured)
        {
            _capturedPrompt = NormalizePrompt(text);
            _approveOneShot = false;
        }
        Add($"Confirmation prompt: {text}");
        _promptWasCaptured = true;
        _status = "Confirmation prompt captured; confirm or cancel manually";
    }

    private unsafe void CaptureSelectedListing(string cause, int? preferredRow = null)
    {
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearchResult>("ItemSearchResult", out var addon)
            || addon == null || !addon->AtkUnitBase.IsVisible || addon->Results == null)
        {
            Add($"Listing {cause}; result list unavailable for snapshot.");
            return;
        }

        var list = addon->Results;
        var index = preferredRow ?? list->SelectedItemIndex;
        if (index < 0) index = list->HoveredItemIndex;
        var count = list->GetItemCount();
        if (index < 0 || index >= count)
        {
            Add($"Listing {cause}; selected row unavailable (selected={list->SelectedItemIndex}, hovered={list->HoveredItemIndex}, count={count}).");
            return;
        }

        var renderer = list->GetItemRenderer(index);
        var component = renderer == null ? null : renderer->ComponentNode == null ? null : renderer->ComponentNode->Component;
        if (component == null)
        {
            Add($"Listing {cause}; row={index}, renderer unavailable.");
            return;
        }

        static string Text(AtkTextNode* node) => node == null ? "?" : node->NodeText.AsDalamudSeString().TextValue;
        var infoModule = InfoModule.Instance();
        var itemSearchProxy = infoModule == null ? null : infoModule->GetInfoProxyById(InfoProxyId.ItemSearch);
        var search = (InfoProxyItemSearch*)itemSearchProxy;
        _selectedItemId = search == null ? 0 : search->SearchItemId;
        _selectedListingId = 0;
        var listingRow = renderer->ListItemIndex;
        _selectedListingRow = listingRow;
        if (search != null && listingRow >= 0 && listingRow < Math.Min(search->ListingCount, 100))
        {
            // InfoProxyItemSearch stores its fixed listing array at offset 0x30.
            var listings = (MarketBoardListing*)((byte*)search + 0x30);
            var candidate = listings[listingRow];
            if (candidate.ItemId == _selectedItemId
                && candidate.Quantity == ParseDigits(Text(component->GetTextNodeById(6)))
                && candidate.UnitPrice == ParseDigits(Text(component->GetTextNodeById(5)))
                && (_requiredItemId == 0 || candidate.ItemId == _requiredItemId)
                && (_requiredHq == null || candidate.IsHqItem == _requiredHq.Value))
            {
                _selectedListingId = candidate.ListingId;
                _selectedQuantity = candidate.Quantity;
                _selectedUnitPrice = candidate.UnitPrice;
                _selectedTax = candidate.TotalTax;
                _selectedHq = candidate.IsHqItem;
            }
        }

        Add($"Listing {cause}; item={_selectedItemId}, selected={list->SelectedItemIndex}, hovered={list->HoveredItemIndex}, " +
            $"row={index}, rendererRow={listingRow}, listing={(_selectedListingId == 0 ? "unresolved" : _selectedListingId)}, " +
            $"unit={Text(component->GetTextNodeById(5))}, qty={Text(component->GetTextNodeById(6))}, " +
            $"total={Text(component->GetTextNodeById(8))}, retainer={Text(component->GetTextNodeById(10))}.");
        _sawPurchaseUi = true;
        _status = "Listing row captured; inspect confirmation prompt";
    }

    private unsafe bool TryOpenCheapestLiveOffer(MarketTravelDestination destination, out string reason,
        out IReadOnlyList<MarketListing>? replacementOffers)
    {
        replacementOffers = null;
        reason = string.Empty;
        if (_requiredItemId == 0 || _requiredWorldId != _worldId || _requiredHq == null)
        {
            reason = "Guided item, world, or quality constraint is missing.";
            return false;
        }
        if (GenericHelpers.TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var existingPrompt)
            && existingPrompt != null && existingPrompt->AtkUnitBase.IsVisible)
        {
            reason = "A purchase confirmation is already open; refusing to activate another offer.";
            return false;
        }
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearchResult>("ItemSearchResult", out var addon)
            || addon == null || addon->Results == null)
        {
            reason = "Live seller results or result list are unavailable.";
            return false;
        }

        var info = InfoModule.Instance();
        var proxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch);
        var search = (InfoProxyItemSearch*)proxy;
        if (search == null || search->SearchItemId != _requiredItemId)
        {
            reason = $"Live search item is {(search == null ? 0 : search->SearchItemId)}, expected {_requiredItemId}.";
            return false;
        }

        var list = addon->Results;
        var listingCount = (int)Math.Min(search->ListingCount, 100);
        var rowCount = Math.Min(list->GetItemCount(), listingCount);
        if (rowCount <= 0)
        {
            reason = "No live seller offers were returned.";
            return false;
        }

        var listings = (MarketBoardListing*)((byte*)search + 0x30);
        var bestRow = -1;
        var bestListing = default(MarketBoardListing);
        var authorization = _automaticPurchaseAuthorization;
        var liveOffers = authorization?.MaximumStackTotal != null ? new List<MarketListing>() : null;
        var incomplete = rowCount < listingCount;
        var matchingOfferNotVerified = false;
        for (var row = 0; row < rowCount; row++)
        {
            var candidate = listings[row];
            if (candidate.ListingId == 0 || candidate.ItemId != _requiredItemId || candidate.Quantity == 0 || candidate.UnitPrice == 0)
            {
                incomplete = true;
                continue;
            }
            if (candidate.IsHqItem != _requiredHq.Value
                || authorization?.UnavailableListingIds?.Contains(candidate.ListingId) == true
                || (liveOffers != null && candidate.ListingId == _lastSettledCraftingListingId))
                continue;

            if (liveOffers != null && candidate.UnitPrice <= int.MaxValue && candidate.Quantity <= int.MaxValue)
                liveOffers.Add(new()
                {
                    ListingId = candidate.ListingId,
                    WorldName = destination.WorldName, DataCenter = destination.DataCenter, IsHq = candidate.IsHqItem,
                    PricePerUnit = (int)candidate.UnitPrice, Quantity = (int)candidate.Quantity, TotalTax = candidate.TotalTax,
                });
            if (authorization != null && !authorization.Matches(candidate.Quantity, candidate.UnitPrice, candidate.TotalTax))
                continue;

            var renderer = list->GetItemRenderer(row);
            var component = renderer == null || renderer->ComponentNode == null
                ? null : renderer->ComponentNode->Component;
            if (renderer == null || renderer->ListItemIndex != row || component == null)
            {
                matchingOfferNotVerified = true;
                continue;
            }

            var displayedUnit = ParseDigits(ReadNodeText(component->GetTextNodeById(5)));
            var displayedQuantity = ParseDigits(ReadNodeText(component->GetTextNodeById(6)));
            if (displayedUnit != candidate.UnitPrice || displayedQuantity != candidate.Quantity)
            {
                matchingOfferNotVerified = true;
                continue;
            }

            var candidateTotal = (ulong)candidate.UnitPrice * candidate.Quantity + candidate.TotalTax;
            var bestTotal = (ulong)bestListing.UnitPrice * bestListing.Quantity + bestListing.TotalTax;
            if (bestRow < 0 || candidateTotal < bestTotal)
            {
                bestRow = row;
                bestListing = candidate;
            }
        }

        if (bestRow < 0)
        {
            if (incomplete || matchingOfferNotVerified)
            {
                reason = "Live seller results were incomplete or changed before the authorized stack could be verified. No purchase was submitted.";
                return false;
            }
            replacementOffers = liveOffers;
            reason = authorization == null
                ? "No live offer matched the requested item and quality in the rendered seller rows."
                : $"No live listing matches the authorized stack of {authorization.Quantity} " +
                    (authorization.MaximumStackTotal is { } totalLimit
                        ? $"at or below {totalLimit} gil including tax."
                        : $"at or below {authorization.MaximumUnitPrice} gil per unit.");
            return false;
        }

        var total = (ulong)bestListing.UnitPrice * bestListing.Quantity + bestListing.TotalTax;
        var gil = InventoryManager.Instance();
        if (authorization?.GilCap is { } cap && total > cap)
        {
            reason = $"Matching live stack costs {total} gil including tax, exceeding the configured {cap} gil cap.";
            return false;
        }
        if (authorization != null && (gil == null || gil->GetGil() < total))
        {
            reason = $"Matching live stack costs {total} gil including tax, above the available gil balance.";
            return false;
        }

        _selectedItemId = bestListing.ItemId;
        _selectedListingId = bestListing.ListingId;
        _selectedListingRow = bestRow;
        _selectedQuantity = bestListing.Quantity;
        _selectedUnitPrice = bestListing.UnitPrice;
        _selectedTax = bestListing.TotalTax;
        _selectedHq = bestListing.IsHqItem;
        _automaticOfferRow = bestRow;
        Add($"Opening cheapest live offer: item={bestListing.ItemId}, listing={bestListing.ListingId}, " +
            $"row={bestRow}, quality={(_selectedHq ? "HQ" : "NQ")}, qty={bestListing.Quantity}, " +
            $"unit={bestListing.UnitPrice}, tax={bestListing.TotalTax}, " +
            $"total={(ulong)bestListing.UnitPrice * bestListing.Quantity + bestListing.TotalTax}.");
        Add($"Firing seller-offer callback: ItemSearchResult values=[2,{bestRow}], updateVisibility=true.");
        NativeCallback.Fire((AtkUnitBase*)addon, true, 2, bestRow);
        _status = authorization == null
            ? "Seller-offer callback fired; waiting for native confirmation"
            : "Authorized live stack opened; waiting to submit native confirmation";
        return true;
    }

    private void DrawOneShotApproval()
    {
        if (!_armed)
        {
            ImGui.TextDisabled(_guidedTravelTrace
                ? "Guided diagnostics are capturing travel/search events; purchase approval is not armed."
                : _manualListingCapture
                    ? "Manual addon-event capture is active; purchase approval is not armed."
                    : "Arm capture first, then select a Market Board listing.");
            return;
        }
        if (_automaticPurchaseAuthorization != null)
        {
            ImGui.TextDisabled(_oneShotSubmitted
                ? "Authorized one-stack purchase submitted or canceled; waiting for reconciliation."
                : "Travel-and-purchase authorization active; Vulcan will submit only an exact-size live stack within the price ceiling.");
            return;
        }
        if (!_promptVisible || !_promptWasCaptured)
        {
            ImGui.TextDisabled(_requiredItemId == 0
                ? "Waiting for a seller listing and its native confirmation prompt."
                : "Cheapest matching live offer selected; waiting for its native confirmation prompt.");
            return;
        }
        if (_oneShotSubmitted)
        {
            ImGui.TextDisabled("One-shot request submitted; capture will not submit another.");
            return;
        }

        ImGui.TextWrapped("One-shot purchase test. Approval sends OK on the currently open native confirmation.");
        var cost = (ulong)_selectedQuantity * _selectedUnitPrice + _selectedTax;
        ImGui.Text($"Item {_selectedItemId}; listing {_selectedListingId}; {(_selectedHq ? "HQ" : "NQ")} × {_selectedQuantity}; total {cost:N0} gil.");
        ImGui.SetNextItemWidth(180f);
        ImGui.InputInt("Maximum spend (gil)", ref _maxOneShotSpend);
        ImGui.Checkbox("I approve this exact one-time purchase", ref _approveOneShot);

        var blocked = cost == 0 || _selectedItemId == 0 || _selectedListingId == 0
            || !_baselineCaptured || !_approveOneShot || _maxOneShotSpend <= 0
            || cost > (ulong)_maxOneShotSpend
            || (_requiredItemId != 0 && _selectedItemId != _requiredItemId)
            || (_requiredWorldId != 0 && _worldId != _requiredWorldId)
            || (_requiredHq != null && _selectedHq != _requiredHq.Value);
        using (ImRaii.Disabled(blocked))
        {
            if (ImGui.Button($"Approve and buy once ({cost:N0} gil)"))
            {
                if (TryOneShotPurchase(out var reason))
                    _oneShotSubmitted = true;
                else
                    _status = reason;
            }
        }
    }

    private unsafe bool TryOneShotPurchase(out string reason)
        => TrySubmitPurchase(automatic: false, out reason);

    private unsafe void SubmitAuthorizedAutomaticPurchase()
    {
        if (TrySubmitPurchase(automatic: true, out var reason)) return;
        Add($"Authorized purchase refused: {reason} Sending native Cancel; no purchase submitted.");
        _oneShotSubmitted = true;
        _status = "Offer failed authorization checks; canceled safely";
        RecordGuidedPurchaseAttempt(false, true, _selectedItemId, 0, 0, reason);
        if (GenericHelpers.TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var confirm)
            && confirm != null && confirm->AtkUnitBase.IsVisible)
            NativeCallback.Fire((AtkUnitBase*)confirm, true, 1);
        else
            EndCapture();
    }

    private unsafe bool TrySubmitPurchase(bool automatic, out string reason)
    {
        reason = string.Empty;
        if (!_armed || !_promptVisible || !_baselineCaptured || automatic && (!_automaticPromptReady || !_promptWasCaptured)
            || automatic && _automaticPurchaseAuthorization == null
            || !automatic && (!_approveOneShot || _maxOneShotSpend <= 0))
        {
            reason = automatic ? "Authorized one-stack purchase is not active." : "One-shot approval is not active.";
            return false;
        }
        if (Dalamud.PlayerState.ContentId != _contentId || Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId != _worldId)
        {
            reason = "Character or world changed; refusing purchase.";
            return false;
        }

        var cost = (ulong)_selectedQuantity * _selectedUnitPrice + _selectedTax;
        var maximumSpend = automatic
            ? _automaticPurchaseAuthorization!.GilCap
            : (ulong?)_maxOneShotSpend;
        if (cost == 0 || maximumSpend.HasValue && cost > maximumSpend.Value)
        {
            reason = "Purchase total is zero or exceeds the configured gil cap.";
            return false;
        }
        if (automatic && !_automaticPurchaseAuthorization!.Matches(_selectedQuantity, _selectedUnitPrice, _selectedTax))
        {
            reason = "Selected live listing does not match the authorized stack size or price ceiling.";
            return false;
        }
        if (!GenericHelpers.TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var confirm)
            || confirm == null || !confirm->AtkUnitBase.IsVisible || confirm->YesButton == null
            || !confirm->YesButton->IsEnabled || confirm->PromptText == null)
        {
            reason = "Native confirmation or enabled OK button unavailable; refusing purchase.";
            return false;
        }

        var currentPrompt = NormalizePrompt(confirm->PromptText->NodeText.AsDalamudSeString().TextValue);
        if (!string.Equals(currentPrompt, _capturedPrompt, StringComparison.Ordinal))
        {
            reason = "Confirmation text changed; capture and review the new prompt.";
            return false;
        }
        if (!TryReadLiveListing(out var live, out reason)) return false;
        if (live.ListingId != _selectedListingId || live.ItemId != _selectedItemId
            || live.Quantity != _selectedQuantity || live.UnitPrice != _selectedUnitPrice
            || live.TotalTax != _selectedTax || live.IsHqItem != _selectedHq)
        {
            reason = "Live listing changed since preview; refusing purchase.";
            return false;
        }
        if (automatic && (!_automaticPurchaseAuthorization!.Matches(live.Quantity, live.UnitPrice, live.TotalTax)
            || _automaticPurchaseAuthorization.UnavailableListingIds?.Contains(live.ListingId) == true))
        {
            reason = "Live offer is outside the authorized quantity or price ceiling.";
            return false;
        }
        if (!TryReadPurchaseBalances(_selectedItemId, out var currentGil, out var currentItems) || currentGil < cost)
        {
            reason = "Current gil balance is unavailable or below the purchase total.";
            return false;
        }

        if (automatic && _automaticPurchaseAuthorization!.CanSubmit?.Invoke() == false)
        {
            reason = _automaticPurchaseAuthorization.SubmissionRefusedReason
                ?? "Timed-node fallback is no longer eligible; leaving the material to gathering.";
            return false;
        }

        _baselineGil = currentGil;
        _baselineItemCount = currentItems;
        _oneShotSubmitted = true;
        _nativePurchaseSent = true;
        _deadline = _clock.Elapsed.TotalSeconds + 30;
        Add($"{(automatic ? "Travel-and-purchase authorization" : "One-shot approval")}; " +
            $"sending native OK for item={live.ItemId}, listing={live.ListingId}, qty={live.Quantity}, total={cost}.");
        _status = "One-shot submitted; awaiting purchase request and receipt";
        try { NativeCallback.Fire((AtkUnitBase*)confirm, true, 0); }
        catch (Exception ex) { Add($"Native OK callback returned an error; waiting for settlement: {ex.GetBaseException().Message}"); }
        return true;
    }

    private unsafe bool TryReadLiveListing(out MarketBoardListing live, out string reason)
    {
        live = default;
        reason = string.Empty;
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearchResult>("ItemSearchResult", out var results)
            || results == null || !results->AtkUnitBase.IsVisible || results->Results == null
            || _selectedListingRow < 0 || _selectedListingRow >= results->Results->GetItemCount())
        {
            reason = "Live listing results unavailable; refusing purchase.";
            return false;
        }

        var info = InfoModule.Instance();
        var proxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch);
        var search = (InfoProxyItemSearch*)proxy;
        if (search == null || _selectedListingRow >= Math.Min(search->ListingCount, 100))
        {
            reason = "Live Market Board listing data unavailable; refusing purchase.";
            return false;
        }

        var renderer = results->Results->GetItemRenderer(_selectedListingRow);
        var component = renderer == null || renderer->ComponentNode == null ? null : renderer->ComponentNode->Component;
        if (component == null)
        {
            reason = "Live listing row unavailable; refusing purchase.";
            return false;
        }

        var unit = ParseDigits(ReadNodeText(component->GetTextNodeById(5)));
        var quantity = ParseDigits(ReadNodeText(component->GetTextNodeById(6)));
        var listings = (MarketBoardListing*)((byte*)search + 0x30);
        live = listings[_selectedListingRow];
        if (renderer->ListItemIndex != _selectedListingRow || live.ItemId != _selectedItemId
            || live.Quantity != quantity || live.UnitPrice != unit)
        {
            reason = "Displayed row no longer matches the captured listing; refusing purchase.";
            return false;
        }
        return true;
    }

    private static unsafe string ReadNodeText(AtkTextNode* node)
        => node == null ? string.Empty : node->NodeText.AsDalamudSeString().TextValue;

    private static string NormalizePrompt(string prompt)
        => string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static uint ParseDigits(string value)
    {
        Span<char> digits = stackalloc char[value.Length];
        var count = 0;
        foreach (var c in value)
            if (char.IsDigit(c)) digits[count++] = c;
        return uint.TryParse(digits[..count], out var result) ? result : 0;
    }

    private unsafe void CaptureBaseline()
    {
        if (_baselineCaptured || _selectedItemId == 0) return;
        if (!TryReadPurchaseBalances(_selectedItemId, out _baselineGil, out _baselineItemCount)) return;
        _baselineCaptured = true;
        Add($"Before confirmation: gil={_baselineGil}, item={_selectedItemId} count={_baselineItemCount}.");
    }

    private static unsafe bool TryReadPurchaseBalances(uint itemId, out uint gil, out uint count)
    {
        gil = count = 0;
        var manager = InventoryManager.Instance();
        if (manager == null || itemId == 0) return false;
        foreach (var inventory in PurchaseInventories)
        {
            var container = manager->GetInventoryContainer(inventory);
            if (container == null || !container->IsLoaded) return false;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && slot->ItemId == itemId)
                    count += (uint)slot->Quantity;
            }
        }
        gil = manager->GetGil();
        return true;
    }

    private unsafe void RecordSettlement(string reason)
    {
        if (!_receiptSeen || !_baselineCaptured) return;
        if (!TryReadPurchaseBalances(_requestedItemId, out var gil, out var itemCount))
        {
            Add($"{reason} Inventory manager unavailable; settlement uncertain.");
            return;
        }
        var gilSpent = _baselineGil >= gil ? _baselineGil - gil : 0;
        var itemsGained = itemCount >= _baselineItemCount ? itemCount - _baselineItemCount : 0;
        var gilMatches = gilSpent == _expectedTotal;
        var itemsMatch = _receiptItemId == _requestedItemId && _receiptQuantity == _requestedQuantity
            && (ulong)_baselineItemCount + _requestedQuantity == itemCount;
        Add($"{reason} Settlement: gil before={_baselineGil}, after={gil}, spent={gilSpent} (expected={_expectedTotal}); " +
            $"item {_requestedItemId} before={_baselineItemCount}, after={itemCount}, gained={itemsGained} (expected={_requestedQuantity}); " +
            $"gilMatch={gilMatches}, itemMatch={itemsMatch}.");
        _status = gilMatches && itemsMatch ? "Receipt and inventory/gil changes match" : "Receipt observed; settlement mismatch/uncertain";
    }

    private void OnPurchaseRequested(IMarketBoardPurchaseHandler request)
    {
        if (!_armed) return;
        if (_requestSeen && _automaticPurchaseAuthorization != null)
        {
            _requestMatchesSelected = false;
            Add($"Unexpected additional purchase request for listing {request.ListingId}; outcome uncertain.");
            return;
        }
        _requestSeen = true;
        _requestedItemId = request.CatalogId;
        _requestedQuantity = request.ItemQuantity;
        _expectedTotal = (uint)Math.Min(uint.MaxValue, (ulong)request.ItemQuantity * request.PricePerUnit + request.TotalTax);
        if (_selectedListingId != 0)
        {
            var matches = request.ListingId == _selectedListingId
                && request.CatalogId == _selectedItemId
                && request.ItemQuantity == _selectedQuantity
                && request.PricePerUnit == _selectedUnitPrice
                && request.TotalTax == _selectedTax
                && request.IsHq == _selectedHq;
            Add($"Request matches captured listing values: {matches}; listing={request.ListingId}/{_selectedListingId}, " +
                $"item={request.CatalogId}/{_selectedItemId}, qty={request.ItemQuantity}/{_selectedQuantity}, " +
                $"unit={request.PricePerUnit}/{_selectedUnitPrice}, tax={request.TotalTax}/{_selectedTax}, HQ={request.IsHq}/{_selectedHq}.");
            if (_oneShotSubmitted && !matches)
            {
                _requestMatchesSelected = false;
                _status = "Submitted request differs from approved listing; outcome uncertain";
            }
        }
        Add($"Purchase request: item={request.CatalogId}, listing={request.ListingId}, retainer={request.RetainerId}, " +
            $"HQ={request.IsHq}, qty={request.ItemQuantity}, unit={request.PricePerUnit}, tax={request.TotalTax}, " +
            $"expected total={(ulong)request.ItemQuantity * request.PricePerUnit + request.TotalTax}.");
        if (_requestMatchesSelected)
            _status = "Request observed; waiting for receipt";
        if (_automaticPurchaseAuthorization != null && _oneShotSubmitted && _requestMatchesSelected && _baselineCaptured)
            _purchaseSettlement = new(_requestedItemId, _requestedQuantity, _expectedTotal, _selectedListingId,
                _baselineGil, _baselineItemCount);
        _deadline = _clock.Elapsed.TotalSeconds + 30;
    }

    private void OnItemPurchased(IMarketBoardPurchase purchase)
    {
        if (!_armed || !_requestSeen) return;
        Add($"Purchase receipt: item={purchase.CatalogId}, qty={purchase.ItemQuantity}.");
        if (!_receiptSeen || _automaticPurchaseAuthorization == null)
            _deadline = _clock.Elapsed.TotalSeconds + 5;
        _receiptSeen = true;
        _receiptItemId = purchase.CatalogId;
        _receiptQuantity = purchase.ItemQuantity;
        _status = "Receipt observed; reconciling inventory and gil";
        if (_automaticPurchaseAuthorization != null)
        {
            _purchaseSettlement?.ObserveReceipt(purchase.CatalogId, purchase.ItemQuantity);
            return;
        }
        RecordSettlement("Receipt received.");
        if (_status == "Receipt and inventory/gil changes match") EndCapture();
    }

    private void RecordGuidedPurchaseAttempt(bool purchased, bool certain, uint itemId, uint quantity, ulong total, string reason,
        IReadOnlyList<MarketListing>? replacementOffers = null, MarketListing? purchasedListing = null,
        ulong unavailableListingId = 0, uint congestedWorldId = 0)
    {
        if (_guidedPurchaseOperationId == Guid.Empty) return;
        _lastGuidedPurchaseAttempt = new(_guidedPurchaseOperationId, purchased, certain, itemId, quantity, total, reason, replacementOffers)
        {
            PurchasedListing = purchasedListing,
            UnavailableListingId = unavailableListingId,
            CongestedWorldId = congestedWorldId,
        };
    }

    private void Add(string message)
    {
        var line = $"[{_clock.Elapsed:hh\\:mm\\:ss\\.fff}] {message}";
        _trace.Add(line);
        if (_trace.Count > 80) _trace.RemoveAt(0);
        GatherBuddy.Log.Information($"[Market Board capture] {message}");
    }

    private static unsafe bool IsMarketBoardOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>("ItemSearch", out var addon) && addon != null && addon->IsVisible;

    private static unsafe string GetVisibleAddons()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>("ItemSearch", out var addon) && addon != null && addon->IsVisible
            ? "ItemSearch" : "unknown";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSellerListCapture();
        Dalamud.MarketBoard.PurchaseRequested -= OnPurchaseRequested;
        Dalamud.MarketBoard.ItemPurchased -= OnItemPurchased;
        if (_armed) Add(_requestSeen ? "Plugin unloaded; submitted outcome unverified." : "Plugin unloaded; capture ended.");
        if (_manualListingCapture) Add("Plugin unloaded; manual listing-open capture ended.");
        if (_guidedTravelTrace) Add("Plugin unloaded; guided travel trace ended.");
        _guidedTravelTrace = false;
        _manualListingCapture = false;
        EndCapture();
    }
}
