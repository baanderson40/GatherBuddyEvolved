using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Crafting;

public partial class CraftingQueueProcessor
{
    private CraftingAcquisitionCoordinator? _acquisition;
    private CraftingAcquisitionPort? _acquisitionPort;
    private TimeSpan _nextTimedFallbackCheck;
    public string AcquisitionStatus { get; private set; } = string.Empty;
    private string? _stickyVendorItem;
    private string? _stickyMarketboardItem;
    private string? _stickyHuntItem;

    /// <summary>Item named by the Purchasing / Market Board pill; kept from the run's own updates through that item's cleanup.</summary>
    public string? ActivePurchaseItemName
    {
        get
        {
            RefreshStickyAcquisitionItems();
            return _currentState is QueueState.PurchasingMaterials or QueueState.WaitingForVendorCleanup ? _stickyVendorItem
                : IsAcquiringMarketboard ? _stickyMarketboardItem : null;
        }
    }

    /// <summary>Item of this queue's own hunt. Survives stop requests and cleanup; never reads another owner's hunt.</summary>
    public string? ActiveHuntItemName
    {
        get
        {
            RefreshStickyAcquisitionItems();
            return _currentState == QueueState.HuntingMaterials ? _stickyHuntItem : null;
        }
    }

    private void RefreshStickyAcquisitionItems()
    {
        var vendor = _currentState is QueueState.PurchasingMaterials or QueueState.WaitingForVendorCleanup;
        if (vendor && _acquisition != null
            && GatherBuddy.VendorPurchaseManager?.GetActiveItemNameForSession(_acquisition.VendorSessionId) is { Length: > 0 } vendorLive)
            _stickyVendorItem = vendorLive;
        if (!vendor) _stickyVendorItem = null;

        var marketboard = IsAcquiringMarketboard;
        // Cleanup between items still belongs to the previous item, whose proposal is already replaced by the next one.
        var liveStates = _currentState is QueueState.AwaitingMarketboardApproval or QueueState.MarketboardTravel
            or QueueState.MarketboardPurchasing || _currentState == QueueState.MarketboardCleanup && _stickyMarketboardItem == null;
        if (liveStates && _acquisitionPort?.MarketboardActiveItemName is { Length: > 0 } marketboardLive)
            _stickyMarketboardItem = marketboardLive;
        if (!marketboard) _stickyMarketboardItem = null;

        var hunting = _currentState == QueueState.HuntingMaterials;
        if (hunting && _acquisition != null && GatherBuddy.MobHunt.Owner == _acquisition.SessionId
            && GatherBuddy.MobHunt.Progress is { } progress && !string.IsNullOrWhiteSpace(progress.Name))
            _stickyHuntItem = progress.Name;
        if (!hunting) _stickyHuntItem = null;
    }
    public MarketboardPurchaseProposal? MarketboardPurchaseProposal => _acquisition?.MarketboardProposal;
    public IReadOnlyList<string> AcquisitionShortages { get; private set; } = Array.Empty<string>();
    public bool CanRetryMaterialAcquisition => _executionPlan?.InventoryOnly != true;
    public string AcquisitionPolicyDescription => _executionPlan?.PurchasePolicy.Enabled == true
        ? $"Purchase policy: {_executionPlan.PurchasePolicy.Origin}; gil cap={_executionPlan.PurchasePolicy.MaximumGilSpendPerRun?.ToString() ?? "unlimited"}; GC seal reserve={_executionPlan.PurchasePolicy.GrandCompanySealReserve}; reserves: {string.Join(", ", _executionPlan.PurchasePolicy.CurrencyReservesByItemId.Select(p => $"{p.Key}={p.Value}"))}"
        : string.Empty;
    internal bool IsAcquiringMarketboard => _currentState is QueueState.PlanningMarketboard
        or QueueState.AwaitingMarketboardApproval or QueueState.MarketboardTravel or QueueState.MarketboardPurchasing
        or QueueState.MarketboardCleanup;
    public bool IsAcquiringMaterials => IsAcquiringMarketboard || _currentState is QueueState.PlanningAcquisition
        or QueueState.WaitingForVendorData or QueueState.PurchasingMaterials or QueueState.WaitingForVendorCleanup
        or QueueState.HuntingMaterials;

    private void BeginMaterialAcquisition()
    {
        if (_executionPlan == null) return;
        // Retainer departure travel is only for accessing the bell. Crafting gets
        // a fresh final-return receipt after purchases/gathering settle.
        _homeTravel?.Cancel();
        _homeTravel = new PreCraftHomeTravelHost();
        _acquisitionPort ??= new(_executionPlan);
        _nextTimedFallbackCheck = default;
        _acquisition = new(_executionPlan.AcquisitionSessionId, _executionPlan.PurchasePolicy, _acquisitionPort, DateTime.UtcNow);
        _currentState = QueueState.PlanningAcquisition;
        AcquisitionStatus = $"Policy: {_executionPlan.PurchasePolicy.Origin}; gil purchase cap={_executionPlan.PurchasePolicy.MaximumGilSpendPerRun?.ToString() ?? "unlimited"}. Planning acquisition.";
        GatherBuddy.Log.Information($"[Vulcan Acquisition][{_executionPlan.AcquisitionSessionId}][P4][Start] run={_executionPlan.AcquisitionRunId}; list={_executionPlan.ListId}; policy={_executionPlan.PurchasePolicy.Origin}; enabled={_executionPlan.PurchasePolicy.Enabled}; currentInventoryOnly=True; retainerRestock={_executionPlan.RetainerRestock}; debugOverrides=False");
        StateChanged?.Invoke(_currentState);
    }

    private void TryStartTimedMarketboardFallback()
    {
        if (_acquisitionPort is not { TimedFallbackEnabled: true } port
            || _acquisition is not { State: CraftingAcquisitionState.ReadyForGather } acquisition
            || _runClock.Elapsed < _nextTimedFallbackCheck)
            return;

        _nextTimedFallbackCheck = _runClock.Elapsed + TimeSpan.FromSeconds(2);
        if (GatherBuddy.AutoGather.TaskManager.IsBusy || !port.CanSwitchFromGathering()
            || !port.TryBeginTimedFallback(port.BuildGatherTargets(acquisition)))
            return;

        _currentState = QueueState.PlanningMarketboard;
        acquisition.BeginTimedFallback(DateTime.UtcNow);
        AcquisitionStatus = acquisition.Status;
        CraftingGatherBridge.ConfirmQueueGatherHandoff();
        CraftingGatherBridge.DeleteTemporaryGatherList();
        GatherBuddy.Log.Information($"[Vulcan Acquisition][{acquisition.SessionId}] Checking Market Board fallback for timed-node shortages.");
        StateChanged?.Invoke(_currentState);
    }

    private void UpdateMaterialAcquisition()
    {
        if (_acquisition == null) return;
        _acquisition.Tick(DateTime.UtcNow);
        var previous = _currentState;
        var previousStatus = AcquisitionStatus;
        AcquisitionStatus = _acquisition.Status;
        _currentState = _acquisition.State switch
        {
            CraftingAcquisitionState.Planning => QueueState.PlanningAcquisition,
            CraftingAcquisitionState.WaitingForVendorData => QueueState.WaitingForVendorData,
            CraftingAcquisitionState.Purchasing => QueueState.PurchasingMaterials,
            CraftingAcquisitionState.WaitingForCleanup => QueueState.WaitingForVendorCleanup,
            CraftingAcquisitionState.Hunting => QueueState.HuntingMaterials,
            CraftingAcquisitionState.PlanningMarketboard => QueueState.PlanningMarketboard,
            CraftingAcquisitionState.AwaitingMarketboardApproval => QueueState.AwaitingMarketboardApproval,
            CraftingAcquisitionState.MarketboardTravel => QueueState.MarketboardTravel,
            CraftingAcquisitionState.MarketboardPurchasing => QueueState.MarketboardPurchasing,
            CraftingAcquisitionState.MarketboardCleanup => QueueState.MarketboardCleanup,
            CraftingAcquisitionState.Failed => QueueState.AcquisitionFailed,
            CraftingAcquisitionState.Cancelled => QueueState.Cancelled,
            _ => QueueState.WaitingForGather,
        };
        RefreshStickyAcquisitionItems();
        if (previous != _currentState)
        {
            GatherBuddy.Log.Information($"[Vulcan Acquisition][{_acquisition.SessionId}][P4][State] {_currentState}: {AcquisitionStatus}");
            StateChanged?.Invoke(_currentState);
        }
        else if ((IsAcquiringMarketboard || _currentState == QueueState.HuntingMaterials) && !string.IsNullOrEmpty(AcquisitionStatus) && AcquisitionStatus != previousStatus)
        {
            GatherBuddy.Log.Debug($"[Vulcan Acquisition][{_acquisition.SessionId}][P4][Status] {_currentState}: {AcquisitionStatus}");
        }
        if (_acquisition.State == CraftingAcquisitionState.ReadyForGather)
        {
            _acquisitionPort?.EndTimedFallback();
            ReportAcquisitionShortages(_acquisition.FinalPlan!, onlyUnresolved: true);
            CraftingGatherBridge.CreateGatherListForMissingIngredients(_acquisitionPort!.BuildGatherTargets(_acquisition), _acquisitionPort.ReduceItems);
            if (_currentState == QueueState.WaitingForGather && !GatherBuddy.AutoGather.Enabled && !CraftingGatherBridge.IsGatheringComplete())
                BlockAcquisition("Gathering could not start. Check gathering dependencies and remaining materials.", QueueState.AcquisitionFailed);
        }
        else if (_currentState is QueueState.AcquisitionFailed or QueueState.Cancelled)
        {
            YesAlready.Unlock();
            Communicator.PrintError($"[Vulcan] {AcquisitionStatus}");
        }
    }

    private bool ValidateAcquiredMaterials()
    {
        // Freeze expanded intent after initial acquisition. Rebuilding from the saved
        // list after partial crafting would resurrect completed work.
        if (_acquisitionPort != null) _acquisitionPort.RemainingRequirements = BuildRemainingRequirements;
        _readinessSelected = false;
        return SelectReadyCraft();
    }

    public void RecheckAcquiredMaterials()
    {
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true) return;
        if (_currentState != QueueState.BlockedByMaterials) return;
        if (_executionPlan?.InventoryOnly == true)
        {
            _missingIngredientFailures.Clear();
            if (!SelectReadyCraft()) return;
            _paused = false;
            _pauseReason = string.Empty;
            YesAlready.Lock();
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
            return;
        }
        if (_acquisitionPort == null || !_acquisitionPort.CanContinue(out _))
        {
            AcquisitionStatus = "Stop other automation and close interactions before rechecking materials.";
            return;
        }
        _missingIngredientFailures.Clear();
        if (!ValidateAcquiredMaterials()) return;
        _paused = false;
        _pauseReason = string.Empty;
        YesAlready.Lock();
        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    public void RetryMaterialAcquisition()
    {
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true) return;
        if (_currentState != QueueState.BlockedByMaterials || _executionPlan == null) return;
        if (_executionPlan.InventoryOnly)
        {
            AcquisitionStatus = "This Crafting Log queue is inventory-only. Recheck materials after restocking manually.";
            return;
        }
        if (CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleNormal
            || _acquisitionPort == null || !_acquisitionPort.CanContinue(out _))
        {
            AcquisitionStatus = "Close crafting/vendor interactions and stop other automation before retrying acquisition.";
            return;
        }
        _acquisitionPort.RemainingRequirements = BuildRemainingRequirements;
        try { _acquisitionPort.PrepareRetry(); }
        catch (Exception ex)
        {
            BlockAcquisition($"Acquisition retry refused: {ex.Message}", QueueState.AcquisitionFailed);
            return;
        }
        _missingIngredientFailures.Clear();
        _readinessSelected = false;
        _paused = false;
        _pauseReason = string.Empty;
        YesAlready.Lock();
        BeginMaterialAcquisition();
    }

    public bool ApproveMarketboardPurchase()
    {
        if (_currentState != QueueState.AwaitingMarketboardApproval || _acquisition == null) return false;
        return _acquisition.ApproveMarketboardPurchase();
    }

    private void BlockAcquisition(string reason, QueueState state = QueueState.BlockedByMaterials)
    {
        _preparationGate.Suspend(_runClock.Elapsed);
        _inventoryRecovery?.Cancel();
        _inventoryRecovery = null;
        _resumeGatherAfterInventory = false;
        AcquisitionStatus = reason;
        _currentState = state;
        _tasks.Clear();
        YesAlready.Unlock();
        CraftingGatherBridge.DeleteTemporaryGatherList();
        GatherBuddy.Log.Warning($"[Vulcan Acquisition][{_executionPlan?.AcquisitionSessionId}][P4][{state}] {reason}");
        StateChanged?.Invoke(_currentState);
    }

    private void ReportAcquisitionShortages(MaterialAcquisitionPlan plan, bool onlyUnresolved)
    {
        var sheet = Dalamud.GameData.GetExcelSheet<Item>();
        var shortages = new List<string>();
        foreach (var item in plan.Materials)
        {
            var quantity = onlyUnresolved ? item.UnresolvedDemand.Total : item.DemandAfterInventory.Total;
            if (quantity <= 0) continue;
            var name = sheet != null && sheet.TryGetRow(item.ItemId, out var row) ? row.Name.ExtractText() : $"Item {item.ItemId}";
            var original = _acquisition?.PurchasePlan?.Materials.FirstOrDefault(m => m.ItemId == item.ItemId);
            var shortage = original?.PrimaryShortage;
            var reason = shortage != null
                ? DescribeShortageReason(shortage.Reason)
                : _acquisition?.PurchaseFailureReason
                    ?? (item.UnresolvedDemand.RequiredHQ > 0 ? "required HQ unavailable" : "inventory still short after acquisition");
            var purchaseInput = _acquisition?.PurchaseInput;
            var capturedOffers = purchaseInput?.Offers.Where(offer => offer.ItemId == item.ItemId).ToList() ?? [];
            var offerDetails = capturedOffers.Count == 0
                ? "resolverOffers=0"
                : $"resolverOffers={capturedOffers.Count}; " + string.Join(" | ", capturedOffers.Take(2).Select(offer =>
                    $"npc={offer.Vendor.NpcId}/{offer.Vendor.MenuShopType}; shop={offer.Vendor.ShopId}; source={offer.Vendor.SourceShopId}:{offer.Vendor.SourceItemIndex}; currency={offer.CurrencyItemId}/{offer.CurrencyGroup}; cost={offer.CostPerTransaction}; output={offer.OutputQuantityPerTransaction}; supported={offer.Supported}; access={offer.Access}; rejected={MaterialAcquisitionPlanner.GetOfferRejection(offer, purchaseInput!.Policy)?.ToString() ?? "none"}; reason={offer.RejectionReason ?? "none"}"));
            var line = $"{quantity} × {name} — {reason}";
            shortages.Add(line);
            if (!AcquisitionShortages.Contains(line))
            {
                GatherBuddy.Log.Warning($"[Vulcan Acquisition][{plan.SessionId}][P4][Shortage] {line}; {offerDetails}");
                Communicator.Print($"[Vulcan] Material shortage: {line}.");
            }
        }
        AcquisitionShortages = shortages.AsReadOnly();
    }

    private static string DescribeShortageReason(MaterialShortageReason reason) => reason switch
    {
        MaterialShortageReason.InsufficientCurrency => "insufficient currency",
        MaterialShortageReason.CurrencyDisallowed => "currency or purchase source is disabled",
        MaterialShortageReason.ReserveReached => "protected currency reserve reached",
        MaterialShortageReason.SpendingCapReached => "spending limit reached",
        MaterialShortageReason.UnsupportedOffer => "no supported vendor offer",
        MaterialShortageReason.VendorInaccessible => "vendor is inaccessible",
        MaterialShortageReason.InventoryCapacity => "inventory capacity reached",
        MaterialShortageReason.RequiredQualityUnavailable => "required HQ unavailable",
        MaterialShortageReason.PurchaseInterrupted => "purchase interrupted",
        MaterialShortageReason.PartialPurchase => "purchase was only partially fulfilled",
        MaterialShortageReason.VendorDataUnavailable => "vendor data unavailable",
        MaterialShortageReason.BundleQuantityMismatch => "vendor bundle does not match needed quantity",
        MaterialShortageReason.PurchasingDisabled => "automatic purchasing is disabled",
        _ => "purchase unavailable",
    };
}
