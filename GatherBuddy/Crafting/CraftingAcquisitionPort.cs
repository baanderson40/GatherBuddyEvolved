using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Automation;
using GatherBuddy.Classes;
using GatherBuddy.Enums;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using GatherBuddy.Vulcan.Vendors;

namespace GatherBuddy.Crafting;

/// <summary>Game-thread adapter. Never reads Debug preview settings or creates saved shopping lists.</summary>
internal sealed class CraftingAcquisitionPort(CraftingExecutionPlan executionPlan) : ICraftingAcquisitionPort
{
    private readonly MarketboardPurchaseSettings _marketboardSettings = executionPlan.MarketboardPurchases;
    private readonly MobHuntSettings _mobHunting = executionPlan.MobHunting;
    private readonly HashSet<uint> _attemptedHunts = new();
    private DateTime? _mobDataWaitStarted;
    private bool _waitingForExternalHunter;
    private readonly Dictionary<(uint ItemId, bool IsHq, string World), MarketboardOfferHistory> _marketboardOfferHistory = new();
    private readonly Dictionary<uint, ulong> _marketboardSpendByItem = new();
    private readonly HashSet<(uint ItemId, bool IsHq)> _marketboardFinishedTargets = new();
    private readonly HashSet<(uint ItemId, bool IsHq, string World)> _marketboardSkippedWorlds = new();
    private readonly HashSet<string> _marketboardCongestedWorlds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<uint> _marketboardFreshItems = new();
    private MarketboardPurchaseProposal? _marketboardProposal;
    private MarketTravelDestination? _marketboardDestination;
    private MarketListing? _marketboardPlannedOffer;
    private Guid _marketboardOperationId;
    private uint _marketboardActiveItemId;
    private bool _marketboardActiveQuality;
    private bool _marketboardApproved;
    private readonly MarketTravelStartGate _marketboardStartGate = new();
    private MarketboardPurchaseProposal? _marketboardStartGateProposal;
    private string _marketboardStartGateBlocker = string.Empty;
    private bool _marketboardAttemptActive;
    private bool _marketboardCleanupPending;
    private bool _keepMarketboardOpenAfterCleanup;
    private MarketTravelDestination? _marketboardSettledDestination;
    private ulong _marketboardCharacter;
    private uint _marketboardHomeWorld;
    private bool _marketboardReturnAttempted;
    private Guid _marketboardReturnRequestId;
    private string? _marketboardReturnError;
    private DateTime _marketboardWaitStarted;
    private DateTime? _marketboardVendorRouteWaitStarted;
    private string _marketboardStatus = string.Empty;
    private readonly HashSet<uint> _attemptedTimedFallback = new();
    private Dictionary<uint, int>? _timedFallbackTargets;
    private bool _marketboardPaused;
    private bool _runStopTravelAborted;

    public Func<Dictionary<uint, IngredientQualityDemand>>? RemainingRequirements { get; set; }
    public void PrepareRetry() => executionPlan.AcquisitionRun.Retry(Service.Execution.LastResult);
    private TransientVendorPurchaseService Service => GatherBuddy.TransientVendorPurchases;
    public TransientVendorState PurchaseState => Service.Execution.State;
    public TransientVendorResult? PurchaseResult => Service.Execution.LastResult;
    public string PurchaseStatus => $"{Service.Execution.Status}. {GatherBuddy.VendorPurchaseManager.StatusText}";
    public bool MarketboardPurchasesEnabled => _marketboardSettings.Enabled;
    private bool DeferGemstones => _mobHunting.Enabled && _mobHunting.Priority[0] != MobDropSource.BicolorGemstones;
    public IReadOnlyList<MobDropSource> FollowupSources => !_mobHunting.Enabled
        ? [MobDropSource.MarketBoard]
        : _mobHunting.Priority.Where(source => source != MobDropSource.BicolorGemstones || DeferGemstones).ToArray();
    private bool WaitingForMobData => !MobDropInfoCache.IsInitialized && _mobDataWaitStarted is { } since
        && DateTime.UtcNow - since < CraftingAcquisitionCoordinator.DataTimeout;
    private uint _resumeHuntItem, _resumeHuntMob;
    private bool _resumeHuntPending;
    private DateTime? _resumeWaitSince;
    // After an AutoRetainer pass interrupts a hunt, stay parked on the hunt (not the Market Board) until Vulcan can restart it.
    private bool ResumeHuntWaiting
    {
        get
        {
            if (!_resumeHuntPending) return false;
            if (GatherBuddy.AutoRetainerIntegration?.CanStartAutomation(false) == false) return true;
            if (_resumeWaitSince is { } since && DateTime.UtcNow - since < TimeSpan.FromSeconds(3)) return true;
            _resumeHuntPending = false;
            return false;
        }
    }
    public bool MobHuntActive => GatherBuddy.MobHunt.Owner == executionPlan.AcquisitionSessionId || WaitingForMobData
        || _waitingForExternalHunter && !MobHuntService.HunterIdle || ResumeHuntWaiting;
    public string MobHuntStatus => WaitingForMobData ? "Waiting for mob-drop data."
        : _resumeHuntPending ? "Hunt paused for AutoRetainer; it resumes afterwards."
        : _waitingForExternalHunter ? "Waiting for the existing WahTools hunt to end." : GatherBuddy.MobHunt.Status;
    public void StopMobHunt(Guid session) => GatherBuddy.MobHunt.RequestStop(session);
    public string MarketboardPurchaseStatus => _marketboardStatus;
    // Item of the purchase in progress, for the status headline. Null when no purchase is active.
    public string? MarketboardActiveItemName => _marketboardProposal?.ItemName
        ?? (_marketboardActiveItemId != 0 && (_marketboardAttemptActive || _marketboardCleanupPending) ? GetItemName(_marketboardActiveItemId) : null);
    public MarketboardPurchaseProposal? MarketboardProposal => _marketboardProposal;
    public bool TimedFallbackEnabled => MarketboardPurchasesEnabled && _marketboardSettings.BuyTimedNodeShortages;

    private MarketboardOfferHistory OfferHistory(uint itemId, bool isHq, string world)
    {
        var key = (itemId, isHq, world.ToUpperInvariant());
        if (!_marketboardOfferHistory.TryGetValue(key, out var history))
            _marketboardOfferHistory[key] = history = new();
        return history;
    }

    public bool TryBeginTimedFallback(Dictionary<uint, int> gatherTargets)
    {
        if (!CraftingQueueProcessor.TryCaptureCraftInventory(gatherTargets.Keys, out var inventory)) return false;
        var candidates = new Dictionary<uint, int>();
        var now = AutoGather.AutoGather.AdjustedServerTime;
        var threshold = now.AddMinutes(_marketboardSettings.TimedNodeWaitMinutes);
        foreach (var (itemId, target) in gatherTargets)
        {
            if (inventory[itemId].NQ >= target) continue;
            if (!TryGetNextTimedWindow(itemId, now, out var next) || next <= now) return false;
            // Auto and Reduce items both fall back to the Market Board once their (source) windows are far enough away.
            if (next < threshold || _attemptedTimedFallback.Contains(itemId)
                || executionPlan.MaterialAcquisitionMethods.GetValueOrDefault(itemId, MaterialAcquisitionMethod.Auto)
                    .Kind is not (MaterialAcquisitionMethodKind.Auto or MaterialAcquisitionMethodKind.Reduce)
                || GatherBuddy.MarketboardService?.GetItem(itemId) == null)
                continue;
            candidates.Add(itemId, target);
        }
        if (candidates.Count == 0) return false;

        _timedFallbackTargets = candidates;
        _attemptedTimedFallback.UnionWith(candidates.Keys);
        return true;
    }

    public void EndTimedFallback() => _timedFallbackTargets = null;

    private bool TryGetNextTimedWindow(uint itemId, TimeStamp now, out TimeStamp next)
    {
        next = TimeStamp.MaxValue;
        if (executionPlan.MaterialAcquisitionMethods.GetValueOrDefault(itemId, MaterialAcquisitionMethod.Auto).Kind
            == MaterialAcquisitionMethodKind.Reduce)
            return TryGetNextReductionWindow(itemId, now, out next);
        return TryGetNextGatherableWindow(itemId, now, includeEphemeral: false, out next);
    }

    /// <summary>A Reduce material is gathered through its collectable sources, which are usually ephemeral nodes.</summary>
    private static bool TryGetNextReductionWindow(uint resultItemId, TimeStamp now, out TimeStamp next)
    {
        var starts = ReductionSources.For(resultItemId).Select(source =>
            TryGetNextGatherableWindow(source, now, includeEphemeral: true, out var start) ? start : (TimeStamp?)null);
        var earliest = AetherialReduction.EarliestSourceWindow(starts);
        next = earliest ?? TimeStamp.MaxValue;
        return earliest != null;
    }

    private static bool TryGetNextGatherableWindow(uint itemId, TimeStamp now, bool includeEphemeral, out TimeStamp next)
    {
        next = TimeStamp.MaxValue;
        if (!GatherBuddy.GameData.Gatherables.TryGetValue(itemId, out var item)) return false;
        foreach (var location in item.Locations)
        {
            // A normal source or unknown schedule must not trigger purchases.
            if (location is not GatheringNode node
                || !(node.NodeType is NodeType.Legendary or NodeType.Unspoiled or NodeType.Clouded
                    || includeEphemeral && node.NodeType == NodeType.Ephemeral)
                || node.GatheringType.ToGroup() is not (GatheringType.Miner or GatheringType.Botanist))
                return false;
            var window = node.Times.NextUptime(now);
            // Auto-Gather already tried this open window (gathered or found it empty), so only later windows can help.
            if (window.Start <= now && window.End > now
                && GatherBuddy.AutoGather?.DebugVisitedTimedLocations.TryGetValue(node, out var visited) == true
                && visited.Start <= now && visited.End > now)
                window = node.Times.NextUptime(window.End);
            if (window == TimeInterval.Always || window == TimeInterval.Invalid || window == TimeInterval.Never
                || window.End <= now)
                return false;
            next = next.Min(window.Start);
        }
        return next != TimeStamp.MaxValue;
    }

    private bool TimedWindowStillClosed(uint itemId)
    {
        var now = AutoGather.AutoGather.AdjustedServerTime;
        return TryGetNextTimedWindow(itemId, now, out var next) && next > now;
    }

    public MaterialAcquisitionPlanningInput? Capture(Guid session, ResolvedVendorPurchasePolicy policy, bool allowPurchasing)
        => CaptureSnapshot(session, policy, allowPurchasing, gemstonesOnly: false);

    public MaterialAcquisitionPlanningInput? CaptureGemstones(Guid session, ResolvedVendorPurchasePolicy policy, bool allowPurchasing)
    {
        executionPlan.AcquisitionRun.RegisterGemstoneSession(session);
        return CaptureSnapshot(session, policy, allowPurchasing, gemstonesOnly: true);
    }

    private unsafe MaterialAcquisitionPlanningInput? CaptureSnapshot(Guid session, ResolvedVendorPurchasePolicy policy, bool allowPurchasing,
        bool gemstonesOnly)
    {
        if (_mobHunting.Enabled) MobDropInfoCache.EnsureInitializeStarted();
        var manager = InventoryManager.Instance();
        if (manager == null || Dalamud.Objects.LocalPlayer == null || !GenericHelpers.IsScreenReady()) return null;
        if (RemainingRequirements == null && !executionPlan.TryRefreshForAcquisition()) return null;
        var requirements = RemainingRequirements?.Invoke() ?? executionPlan.Materials.ToDictionary(p => p.Key, p =>
        {
            var demand = executionPlan.IngredientDemands.GetValueOrDefault(p.Key);
            if (demand.Total != p.Value) throw new InvalidOperationException($"Material {p.Key}: quality demand differs from total requirement.");
            return demand;
        });
        var inventory = new Dictionary<uint, AcquisitionInventory>();
        var demands = new List<AcquisitionMaterialDemand>();
        foreach (var (itemId, demand) in requirements)
        {
            var owned = new AcquisitionInventory(checked((int)manager->GetInventoryItemCount(itemId, false, false, false)),
                checked((int)manager->GetInventoryItemCount(itemId, true, false, false)));
            inventory[itemId] = executionPlan.FolderInventory?.Available(itemId, owned) ?? owned;
            var rawItemId = AutoGather.Helpers.Diadem.ApprovedToRawItemIds.GetValueOrDefault(itemId, itemId);
            var method = executionPlan.MaterialAcquisitionMethods.GetValueOrDefault(itemId, MaterialAcquisitionMethod.Auto);
            // Reduce is opt-in per item: Auto keeps its vendor/scrip behavior for reducible materials.
            var canGather = GatherBuddy.GameData.Gatherables.ContainsKey(rawItemId) || GatherBuddy.GameData.Fishes.ContainsKey(rawItemId)
                || method.Kind == MaterialAcquisitionMethodKind.Reduce && ReductionSources.HasSources(itemId) && ReductionSources.Unlocked;
            demands.Add(new(itemId, demand, CanGatherNQ: canGather, CanGatherHQ: false, AllowPurchasing: allowPurchasing)
            {
                Method = method,
            });
        }
        var snapshot = new VendorAcquisitionOfferSnapshot(VendorOfferDataStatus.Ready, Array.Empty<AcquisitionVendorOffer>());
        if (allowPurchasing && policy.Enabled)
        {
            VendorShopResolver.InitializeAsync();
            if (VendorShopResolver.IsInitialized) VendorNpcLocationCache.InitializeAsync(VendorShopResolver.AllVendorNpcIds);
            // Do not reserve currency for offers the transient executor cannot actually execute.
            snapshot = IntegratedMaterialOfferAdapter.Capture(requirements.Keys);
            if (DeferGemstones)
            {
                MobDropInfoCache.EnsureInitializeStarted();
                if (!MobDropInfoCache.IsInitialized)
                    snapshot = snapshot with { Status = VendorOfferDataStatus.Loading };
                else
                {
                    var mobDropIds = demands.Where(IsAutomaticMobDrop).Select(demand => demand.ItemId).ToHashSet();
                    snapshot = snapshot with { Offers = snapshot.Offers.Where(offer =>
                        (offer.CurrencyGroup == VendorCurrencyGroup.BicolorGemstones && mobDropIds.Contains(offer.ItemId))
                        == gemstonesOnly).ToArray() };
                }
            }
            if (executionPlan.FolderInventory is { } folder)
                snapshot = snapshot with { Offers = snapshot.Offers.Where(offer =>
                    !offer.Costs.Any(cost => folder.Protects(cost.CurrencyItemId))).ToArray() };
        }
        var balances = new Dictionary<uint, ulong>();
        var currentSeals = VendorShopResolver.GetCurrentGrandCompanySealCurrencyItemId();
        foreach (var currency in snapshot.Offers.SelectMany(o => o.Costs).Select(c => (c.CurrencyItemId, c.CurrencyGroup)).Distinct())
        {
            if (currency.CurrencyGroup == VendorCurrencyGroup.GrandCompanySeals
                && !GrandCompanySealPolicy.IsCurrentCurrency(currency.CurrencyItemId, currentSeals)) continue;
            balances[currency.CurrencyItemId] = VendorCurrencyAvailabilityResolver.Resolve(currency.CurrencyGroup, currency.CurrencyItemId, "currency").AvailableAmount;
        }
        executionPlan.AcquisitionRun.Observe(Service.Execution.LastResult);
        return new(session, policy, demands, snapshot.Offers, inventory, balances,
            new(new Dictionary<uint, ulong>(), executionPlan.AcquisitionRun.SpendingSnapshot()), snapshot.Status);
    }

    public TransientVendorStartResult StartPurchases(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan,
        Dictionary<uint, uint> inventoryTargets)
    {
        if (executionPlan.FolderInventory is { } folder)
        {
            foreach (var itemId in inventoryTargets.Keys.ToArray())
            {
                var reserved = folder.Reserved(itemId);
                inventoryTargets[itemId] = checked(inventoryTargets[itemId] + (uint)(reserved.NQ + reserved.HQ));
            }
        }
        return Service.StartForCrafting(input.SessionId, input.Policy, plan.Allocations, inventoryTargets);
    }

    /// <summary>Materials this run acquires by gathering and reducing their collectable sources.</summary>
    public IReadOnlySet<uint> ReduceItems
        => executionPlan.MaterialAcquisitionMethods.Where(pair => pair.Value.Kind == MaterialAcquisitionMethodKind.Reduce)
            .Select(pair => pair.Key).ToHashSet();

    public Dictionary<uint, int> BuildGatherTargets(CraftingAcquisitionCoordinator acquisition)
    {
        var targets = acquisition.BuildGatherTargets();
        if (executionPlan.FolderInventory is { } folder)
        {
            foreach (var itemId in targets.Keys.ToArray())
                targets[itemId] = checked(targets[itemId] + folder.Reserved(itemId).NQ);
        }
        return targets;
    }

    public bool CanContinue(out string reason)
    {
        if (!IsAcquisitionReady(out reason)) return false;
        if (!GatherBuddy.AutoGather.Enabled) return true;
        reason = "AutoGather is still active.";
        return false;
    }

    public bool CanSwitchFromGathering()
        => IsAcquisitionReady(out _);

    private static bool IsAutomaticMobDrop(AcquisitionMaterialDemand demand)
        => IsAutomaticMobDrop(demand.ItemId, demand.Method, demand.CanGatherNQ);

    internal static bool IsAutomaticMobDrop(uint itemId, MaterialAcquisitionMethod method, bool canGatherNq)
        => method.Kind == MaterialAcquisitionMethodKind.Auto && IsMobDrop(itemId, canGatherNq);

    internal static bool IsMobDrop(uint itemId, bool canGatherNq)
        => !canGatherNq && MobDropInfoCache.IsKnownDropItem(itemId);

    internal static bool HasHuntZone(MobDropMobInfo mob) => mob.Zones.Any(zone => zone.TerritoryTypeId != 0);

    public bool TryStartMobHunt(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan)
    {
        _waitingForExternalHunter = false;
        if (GatherBuddy.MobHunt.TakeInterrupted(executionPlan.AcquisitionSessionId) is { } interrupted)
        {
            _attemptedHunts.Remove(interrupted.Item);
            _resumeHuntItem = interrupted.Item;
            _resumeHuntMob = interrupted.Mob;
        }
        if (!_mobHunting.Enabled || !MobHuntService.Available || !CanContinue(out _)) return false;
        if (!MobDropInfoCache.IsInitialized)
        {
            if (!plan.Materials.Any(material => material.UnresolvedDemand.Total > material.UnresolvedDemand.RequiredHQ))
                return false;
            _mobDataWaitStarted ??= DateTime.UtcNow;
            return WaitingForMobData;
        }
        var candidates = input.Materials.Where(demand => (demand.Method.Kind is MaterialAcquisitionMethodKind.Auto or MaterialAcquisitionMethodKind.Hunt)
                && IsMobDrop(demand.ItemId, demand.CanGatherNQ))
            .Select(demand => demand.ItemId).ToHashSet();
        foreach (var material in plan.Materials.OrderBy(material => material.ItemId))
        {
            var shortage = material.UnresolvedDemand.Total - material.UnresolvedDemand.RequiredHQ;
            if (shortage <= 0 || !candidates.Contains(material.ItemId) || _attemptedHunts.Contains(material.ItemId))
                continue;
            var mob = MobDropInfoCache.GetDropInfoForItem(material.ItemId).Mobs
                .Where(HasHuntZone)
                .OrderByDescending(mob => material.ItemId == _resumeHuntItem && mob.BNpcNameId == _resumeHuntMob)
                .ThenByDescending(mob => mob.Zones.Any(zone => zone.TerritoryTypeId == Dalamud.ClientState.TerritoryType))
                .ThenBy(mob => mob.BNpcNameId)
                .FirstOrDefault();
            if (mob == null) continue;
            if (!MobHuntService.HunterIdle)
            {
                _waitingForExternalHunter = true;
                return true;
            }
            _attemptedHunts.Add(material.ItemId);
            var name = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(material.ItemId)?.Name.ExtractText()
                ?? $"item {material.ItemId}";
            if (GatherBuddy.MobHunt.TryStart(input.SessionId, mob.BNpcNameId, material.ItemId, name, shortage, manual: false))
            {
                if (material.ItemId == _resumeHuntItem) { _resumeHuntItem = 0; _resumeWaitSince = null; }
                return true;
            }
            if (material.ItemId == _resumeHuntItem && _resumeWaitSince is null) _resumeWaitSince = DateTime.UtcNow;
            // Wait for AutoRetainer or a temporary readiness gap (up to 2 minutes) instead of falling through to the Market Board.
            if (material.ItemId == _resumeHuntItem
                && (GatherBuddy.AutoRetainerIntegration?.CanStartAutomation(false) == false || GatherBuddy.MobHunt.Status.StartsWith("Hunter unavailable"))
                && DateTime.UtcNow - _resumeWaitSince < TimeSpan.FromMinutes(2))
            {
                // AutoRetainer still owns the character: keep the hunt for later instead of falling through to the Market Board.
                _attemptedHunts.Remove(material.ItemId);
                _resumeHuntPending = true;
                return true;
            }
            if (material.ItemId == _resumeHuntItem) { _resumeHuntItem = 0; _resumeWaitSince = null; }
            GatherBuddy.Log.Information($"[Vulcan Acquisition][{input.SessionId}] Skipping Hunter for {name}: {GatherBuddy.MobHunt.Status}");
        }
        return false;
    }

    private bool IsAcquisitionReady(out string reason)
    {
        reason = "Other vendor, travel, or player activity remains active; acquisition cannot advance safely.";
        if (GatherBuddy.MobHunt.Active || GatherBuddy.VendorPurchaseManager.AutomationLease.Owner.HasValue || GatherBuddy.VendorPurchaseManager.IsRunning
            || GatherBuddy.VendorBuyListManager.IsBusy || GatherBuddy.VendorNavigator.IsActive
            || !VendorInteractionHelper.IsReadyToLeaveVendor() || !Dalamud.ClientState.IsLoggedIn
            || Dalamud.Conditions[ConditionFlag.InCombat] || Dalamud.Conditions[ConditionFlag.Crafting]
            || Dalamud.Conditions[ConditionFlag.Gathering] || GatherBuddy.CollectableManager.IsRunning
            || Dalamud.Objects.LocalPlayer == null || !GenericHelpers.IsScreenReady()) return false;
        if (VNavmesh.IsNavigationBusy()
            || Lifestream.Enabled && Lifestream.IsBusy()) return false;
        reason = "Vendor cleanup complete";
        return true;
    }

    public MarketboardAcquisitionProgress AdvanceMarketboard(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan)
    {
        if (!_marketboardSettings.Enabled) return MarketboardAcquisitionProgress.NotRequired;

        if (_marketboardReturnAttempted) return AdvanceMarketboardReturn(input.SessionId);

        if (_marketboardCleanupPending)
        {
            var travel = GatherBuddy.MarketboardTravel;
            if (travel == null)
            {
                _marketboardStatus = "Market Board cleanup coordinator is unavailable.";
                return MarketboardAcquisitionProgress.Failed;
            }

            var cleanup = travel.TickCraftingPurchaseCleanup(input.SessionId, out var status);
            _marketboardStatus = status;
            if (cleanup == MarketboardPurchaseCleanupState.Waiting)
                return MarketboardAcquisitionProgress.CleaningUp;
            if (cleanup == MarketboardPurchaseCleanupState.Failed)
                return MarketboardAcquisitionProgress.Failed;

            _marketboardCleanupPending = false;
            if (!_keepMarketboardOpenAfterCleanup)
            {
                travel.ReleaseCraftingPurchaseOwner(input.SessionId, stopTravel: false);
                _marketboardSettledDestination = null;
            }
            if (_marketboardProposal != null) return MarketboardAcquisitionProgress.Loading;
            return MarketboardAcquisitionProgress.NeedsReconciliation;
        }

        if (_marketboardAttemptActive)
        {
            var travel = GatherBuddy.MarketboardTravel;
            if (travel?.Coordinator.BlocksAutomation == true)
            {
                _marketboardStatus = travel.Coordinator.Status;
                return travel.Coordinator.State == MarketTravelState.Failed
                    ? MarketboardAcquisitionProgress.Failed : MarketboardAcquisitionProgress.Travelling;
            }
            var window = GatherBuddy.VulcanWindow;
            if (window?.TryTakeOwnedMarketboardPurchase(_marketboardOperationId, out var attempt) == true)
            {
                _marketboardAttemptActive = false;
                if (!attempt.Certain)
                {
                    _marketboardStatus = $"Market Board purchase outcome uncertain: {attempt.Reason} Do not retry; reconcile manually.";
                    return MarketboardAcquisitionProgress.Failed;
                }

                if (attempt.CongestedWorldId != 0)
                {
                    if (attempt.Purchased || attempt.Quantity != 0 || attempt.TotalGil != 0
                        || _marketboardDestination is not { } congested || congested.WorldId != attempt.CongestedWorldId)
                    {
                        _marketboardStatus = "Market Board congestion did not match the active unsubmitted purchase.";
                        return MarketboardAcquisitionProgress.Failed;
                    }

                    _marketboardCongestedWorlds.Add(congested.WorldName);
                    _marketboardFreshItems.Remove(_marketboardActiveItemId);
                    GatherBuddy.MarketboardTravel?.ReleaseCraftingPurchaseOwner(input.SessionId, stopTravel: false);
                    _marketboardStatus = attempt.Reason;
                }
                else if (attempt.Purchased)
                {
                    _marketboardSpendByItem[_marketboardActiveItemId] = checked(
                        _marketboardSpendByItem.GetValueOrDefault(_marketboardActiveItemId) + attempt.TotalGil);
                    if (_marketboardDestination is { } boughtAt && (attempt.PurchasedListing ?? _marketboardPlannedOffer) is { } bought)
                        OfferHistory(_marketboardActiveItemId, _marketboardActiveQuality, boughtAt.WorldName).Purchase(bought);
                    _marketboardFreshItems.Remove(_marketboardActiveItemId);
                    _marketboardStatus = $"Bought {attempt.Quantity} × {GetItemName(_marketboardActiveItemId)} for {attempt.TotalGil:N0} gil.";
                }
                else if (_marketboardDestination is { } destination)
                {
                    if (attempt.UnavailableListingId != 0 && attempt.ReplacementOffers is { } refreshedOffers)
                    {
                        OfferHistory(_marketboardActiveItemId, _marketboardActiveQuality, destination.WorldName)
                            .MarkUnavailable(attempt.UnavailableListingId, refreshedOffers.Where(offer => offer.IsHq == _marketboardActiveQuality).ToArray());
                        _marketboardStatus = $"Submitted listing disappeared after refreshing {destination.WorldName}.";
                    }
                    else if (attempt.ReplacementOffers is { } verifiedOffers && _marketboardPlannedOffer is { } rejected)
                    {
                        OfferHistory(_marketboardActiveItemId, _marketboardActiveQuality, destination.WorldName)
                            .Reject(rejected, verifiedOffers);
                        _marketboardStatus = $"No authorized live stack on {destination.WorldName}: {attempt.Reason}";
                    }
                    else
                    {
                        _marketboardSkippedWorlds.Add((_marketboardActiveItemId, _marketboardActiveQuality,
                            destination.WorldName.ToUpperInvariant()));
                        _marketboardStatus = $"Could not verify seller offers on {destination.WorldName}: {attempt.Reason}";
                    }
                }

                _marketboardSettledDestination = attempt.CongestedWorldId == 0 ? _marketboardDestination : null;
                _marketboardDestination = null;
                _marketboardPlannedOffer = null;
                _marketboardProposal = null;
                _marketboardStatus += " Replanning from current inventory.";
                return MarketboardAcquisitionProgress.NeedsReconciliation;
            }
            else if (travel?.Coordinator.State == MarketTravelState.Failed)
            {
                _marketboardStatus = travel.Coordinator.Status;
                return MarketboardAcquisitionProgress.Failed;
            }
            else
            {
                _marketboardStatus = window?.OwnedMarketboardPurchaseStatus(_marketboardOperationId) ?? travel?.PurchaseReviewStatus
                    ?? "Waiting for the authorized Market Board purchase.";
                return MarketboardAcquisitionProgress.Purchasing;
            }
        }

        if (_marketboardProposal != null)
        {
            if (_timedFallbackTargets != null && !TimedWindowStillClosed(_marketboardProposal.ItemId))
            {
                _marketboardProposal = null;
                _marketboardDestination = null;
                _marketboardApproved = false;
                return MarketboardAcquisitionProgress.NeedsReconciliation;
            }
            if (_marketboardSettings.RequireApproval && !_marketboardApproved)
            {
                _marketboardStatus = $"Approve one {(_marketboardProposal.IsHq ? "HQ" : "NQ")} stack of {_marketboardProposal.ItemName} on {_marketboardProposal.WorldName}.";
                return MarketboardAcquisitionProgress.AwaitingApproval;
            }

            if (_marketboardSettledDestination is { } settled && _marketboardDestination is { } next)
            {
                if (settled.WorldId != next.WorldId)
                    return BeginMarketboardCleanup(input.SessionId, keepBoardOpen: false);
                if (settled.ItemId != 0 && settled.ItemId != next.ItemId)
                {
                    _marketboardSettledDestination = settled with { ItemId = 0 };
                    return BeginMarketboardCleanup(input.SessionId, keepBoardOpen: true);
                }
            }

            // Hand-offs (Hunter stopping, a fight ending, a zone load) can leave travel briefly unsafe. Check now, 10 s
            // later and 20 s after that, keeping the approval; the start below revalidates session, authorization and listings.
            if (!ReferenceEquals(_marketboardStartGateProposal, _marketboardProposal))
            {
                _marketboardStartGate.Reset();
                _marketboardStartGateProposal = _marketboardProposal;
            }
            var gateNow = TimeSpan.FromMilliseconds(Environment.TickCount64);
            if (_marketboardStartGate.Waiting && !_marketboardStartGate.Due(gateNow))
            {
                var seconds = Math.Max(1, (int)Math.Ceiling((_marketboardStartGate.NextAttemptAt - gateNow).TotalSeconds));
                _marketboardStatus = $"Waiting for safe travel: {_marketboardStartGateBlocker} " +
                    $"(attempt {_marketboardStartGate.Attempts}/{MarketTravelStartGate.MaxAttempts}; next check in {seconds} s).";
                return MarketboardAcquisitionProgress.Travelling;
            }
            if (_marketboardDestination?.PurchaseAuthorization is not null
                && GatherBuddy.MarketboardTravel is { } gateTravel
                && !gateTravel.Coordinator.CanStart(_marketboardDestination, out var blocker, out var transient)
                && transient)
            {
                var decision = _marketboardStartGate.Check(true, gateNow);
                if (decision == MarketTravelStartGateDecision.Wait)
                {
                    _marketboardStartGateBlocker = blocker;
                    var delay = MarketTravelStartGate.RetryDelays[_marketboardStartGate.Attempts - 1];
                    GatherBuddy.Log.Information($"[Vulcan Acquisition][{input.SessionId}] Market Board travel blocked " +
                        $"(attempt {_marketboardStartGate.Attempts}/{MarketTravelStartGate.MaxAttempts}): {blocker} Retrying in {delay.TotalSeconds:0} s.");
                    _marketboardStatus = $"Waiting for safe travel: {blocker} " +
                        $"(attempt {_marketboardStartGate.Attempts}/{MarketTravelStartGate.MaxAttempts}; next check in {delay.TotalSeconds:0} s).";
                    return MarketboardAcquisitionProgress.Travelling;
                }
                _marketboardStatus = $"Could not start authorized Market Board travel after {MarketTravelStartGate.MaxAttempts} attempts: {blocker}";
                GatherBuddy.Log.Information($"[Vulcan Acquisition][{input.SessionId}] " + _marketboardStatus);
                _marketboardProposal = null;
                _marketboardDestination = null;
                _marketboardApproved = false;
                return MarketboardAcquisitionProgress.Failed;
            }
            // Clear, or a blocker that needs the player: the start below reports it.
            _marketboardStartGate.Reset();

            var reason = string.Empty;
            if (_marketboardDestination?.PurchaseAuthorization is null
                || GatherBuddy.VulcanWindow?.StartCraftingMarketboardPurchase(_marketboardDestination, input.SessionId,
                    out _marketboardOperationId, out reason) != true)
            {
                _marketboardStatus = string.IsNullOrWhiteSpace(reason)
                    ? "Vulcan Market Board purchase controls are unavailable."
                    : "Could not start authorized Market Board travel: " + reason;
                _marketboardProposal = null;
                _marketboardDestination = null;
                _marketboardApproved = false;
                return MarketboardAcquisitionProgress.Failed;
            }

            _marketboardAttemptActive = true;
            _marketboardSettledDestination = null;
            _marketboardCharacter = Dalamud.PlayerState.ContentId;
            _marketboardHomeWorld = Dalamud.Objects.LocalPlayer?.HomeWorld.RowId ?? 0;
            _marketboardApproved = false;
            _marketboardStatus = $"Traveling to {_marketboardDestination.WorldName} for {_marketboardProposal.ItemName} × {_marketboardProposal.Quantity}.";
            return MarketboardAcquisitionProgress.Travelling;
        }

        var scope = GatherBuddy.MarketboardService?.GetPurchaseScope(_marketboardSettings.Scope);
        if (scope == null)
        {
            if (_marketboardWaitStarted == default) _marketboardWaitStarted = DateTime.UtcNow;
            if (DateTime.UtcNow - _marketboardWaitStarted < TimeSpan.FromSeconds(30))
            {
                _marketboardStatus = "Waiting for Market Board catalog and home-world scope.";
                return MarketboardAcquisitionProgress.Loading;
            }
            _marketboardStatus = "Market Board scope unavailable after 30 seconds; continuing with other acquisition.";
            return FinishMarketboardPass(input.SessionId);
        }

        foreach (var material in plan.Materials.OrderBy(material => material.ItemId))
        {
            var demand = input.Materials.FirstOrDefault(row => row.ItemId == material.ItemId);
            var timedFallback = _timedFallbackTargets != null;
            // Reduce items are bought only by the timed-node fallback, when no source window opens soon.
            if (demand == null || demand.Method.Kind != MaterialAcquisitionMethodKind.Auto
                && !(timedFallback && demand.Method.Kind == MaterialAcquisitionMethodKind.Reduce))
                continue;
            if (timedFallback && (!_timedFallbackTargets!.ContainsKey(material.ItemId) || !TimedWindowStillClosed(material.ItemId)))
                continue;
            var isHq = !timedFallback && material.UnresolvedDemand.RequiredHQ > 0;
            var shortage = timedFallback ? material.GatheringDemand.Total
                : isHq ? material.UnresolvedDemand.RequiredHQ
                : material.UnresolvedDemand.Total;
            if (shortage <= 0 || !timedFallback && demand.CanGatherNQ && !isHq) continue;
            var target = (material.ItemId, isHq);
            if (_marketboardFinishedTargets.Contains(target)) continue;

            var service = GatherBuddy.MarketboardService;
            var item = service?.GetItem(material.ItemId);
            if (item == null)
            {
                _marketboardStatus = $"Marketable item data unavailable for item {material.ItemId}.";
                _marketboardFinishedTargets.Add(target);
                continue;
            }
            if (!_marketboardSettings.AllowNonGilVendorFallback)
            {
                if (!VendorShopResolver.IsInitialized)
                {
                    VendorShopResolver.InitializeAsync();
                    var now = DateTime.UtcNow;
                    _marketboardVendorRouteWaitStarted ??= now;
                    if (now - _marketboardVendorRouteWaitStarted < CraftingAcquisitionCoordinator.DataTimeout)
                    {
                        _marketboardStatus = "Waiting for vendor routes before checking Market Board fallback.";
                        return MarketboardAcquisitionProgress.Loading;
                    }

                    _marketboardStatus = "Vendor routes unavailable; skipping Market Board fallback.";
                    GatherBuddy.Log.Warning($"[Vulcan Acquisition][{input.SessionId}] {_marketboardStatus}");
                    return FinishMarketboardPass(input.SessionId);
                }
                _marketboardVendorRouteWaitStarted = null;
                if (VendorShopResolver.HasNonGilVendorRoute(material.ItemId))
                {
                    _marketboardFinishedTargets.Add(target);
                    GatherBuddy.Log.Information($"[Vulcan Acquisition][{input.SessionId}] Market Board fallback disabled for {item.Name}: a non-gil vendor route exists.");
                    continue;
                }
            }
            if (!_marketboardFreshItems.Contains(material.ItemId))
            {
                service!.Request(material.ItemId, scope, force: true);
                _marketboardFreshItems.Add(material.ItemId);
                _marketboardStatus = $"Refreshing {item.Name} listings in {scope.Label}.";
                return MarketboardAcquisitionProgress.Loading;
            }

            var snapshots = service!.Snapshot(material.ItemId, scope);
            if (snapshots.Any(snapshot => snapshot.Pending))
            {
                _marketboardStatus = $"Waiting for {item.Name} listings ({snapshots.Count(snapshot => snapshot.Pending)} scope requests remain).";
                return MarketboardAcquisitionProgress.Loading;
            }

            var offers = snapshots.Where(snapshot => snapshot.Data != null)
                .SelectMany(snapshot => snapshot.Data!.Listings)
                .Where(listing => scope.Targets.Any(targetScope =>
                    targetScope.IsWorld
                        ? string.Equals(targetScope.Name, listing.WorldName, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(targetScope.DataCenter, listing.DataCenter, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var player = Dalamud.Objects.LocalPlayer;
            var currentWorld = player?.CurrentWorld.ValueNullable?.Name.ExtractText();
            var homeWorld = player?.HomeWorld.ValueNullable?.Name.ExtractText();
            var boardOpen = _marketboardSettledDestination is { } board && board.WorldId == player?.CurrentWorld.RowId;
            string? localReplacementWorld = null;
            foreach (var (key, history) in _marketboardOfferHistory)
            {
                if (key.ItemId != material.ItemId || key.IsHq != isHq) continue;
                var cached = offers.Where(listing => listing.IsHq == isHq
                    && string.Equals(listing.WorldName, key.World, StringComparison.OrdinalIgnoreCase)).ToArray();
                offers.RemoveAll(listing => listing.IsHq == isHq
                    && string.Equals(listing.WorldName, key.World, StringComparison.OrdinalIgnoreCase));
                offers.AddRange(history.Merge(cached));
                if (history.HasLiveReplacement && string.Equals(key.World, currentWorld, StringComparison.OrdinalIgnoreCase))
                    localReplacementWorld = key.World;
            }

            offers.RemoveAll(listing => _marketboardCongestedWorlds.Contains(listing.WorldName)
                || _marketboardSkippedWorlds.Contains((material.ItemId, isHq, listing.WorldName.ToUpperInvariant())));
            var gil = GetCurrentGil();
            var remainingCap = _marketboardSettings.GilCapPerShortage is { } cap
                ? cap > _marketboardSpendByItem.GetValueOrDefault(material.ItemId)
                    ? cap - _marketboardSpendByItem.GetValueOrDefault(material.ItemId) : 0
                : ulong.MaxValue;
            var budget = Math.Min(gil, remainingCap);
            var reason = string.Empty;
            if (budget == 0 || !MarketboardShortagePlanner.TryPlanRoute((uint)shortage, isHq, budget, offers,
                    currentWorld, homeWorld, boardOpen,
                    _marketboardSettings.FewerStopsPremiumPercent, localReplacementWorld, _marketboardSettings.AllowedPriceOveragePercent,
                    out var route, out reason))
            {
                _marketboardFinishedTargets.Add(target);
                _marketboardStatus = $"Market Board cannot cover {shortage} × {item.Name}: {(budget == 0 ? "gil balance or cumulative shortage cap exhausted." : reason)}";
                continue;
            }

            var stackPlan = route!.Plan;
            var selected = stackPlan.Stacks[0];
            GatherBuddy.Log.Information($"[Vulcan Acquisition][{input.SessionId}] {item.Name}: {shortage} needed. {reason} Next stack: {selected.Quantity} on {selected.WorldName}.");
            var resolveReason = string.Empty;
            var destination = GatherBuddy.MarketboardTravel?.ResolveDestination(selected, material.ItemId, item.Name, out resolveReason);
            if (destination == null)
            {
                _marketboardSkippedWorlds.Add((material.ItemId, isHq, selected.WorldName.ToUpperInvariant()));
                _marketboardStatus = $"Could not resolve {selected.WorldName}: {resolveReason}";
                return MarketboardAcquisitionProgress.Loading;
            }

            ulong? gilCap = _marketboardSettings.GilCapPerShortage.HasValue ? remainingCap : null;
            var purchaseDestination = destination with
            {
                PurchaseAuthorization = new MarketboardPurchaseAuthorization(
                    checked((uint)selected.Quantity), MaximumUnitPrice: 0, GilCap: gilCap,
                    MaximumStackTotal: selected.StackTotalWithTax)
                {
                    Announce = true,
                    UnavailableListingIds = OfferHistory(material.ItemId, isHq, destination.WorldName).UnavailableListingIds,
                    CanSubmit = () => !CraftingGatherBridge.TrackedCancellationPending && (!timedFallback
                        || !_marketboardPaused && _timedFallbackTargets?.TryGetValue(material.ItemId, out var targetQuantity) == true
                        && TimedWindowStillClosed(material.ItemId)
                        && CraftingQueueProcessor.TryCaptureCraftInventory([material.ItemId], out var inventory)
                        && inventory[material.ItemId].NQ < targetQuantity),
                    SubmissionRefusedReason = timedFallback ? null : "Crafting purchase paused or cancelled.",
                },
            };
            _marketboardActiveItemId = material.ItemId;
            _marketboardActiveQuality = isHq;
            _marketboardDestination = purchaseDestination;
            _marketboardPlannedOffer = selected;
            _marketboardProposal = new(material.ItemId, item.Name, destination.WorldName, isHq,
                checked((uint)selected.Quantity), selected.StackTotalWithTax, stackPlan.EstimatedGil, checked((uint)shortage));
            _marketboardApproved = false;
            _marketboardStatus = $"Market Board proposal ready for {item.Name} on {destination.WorldName}.";
            return _marketboardSettings.RequireApproval
                ? MarketboardAcquisitionProgress.AwaitingApproval
                : MarketboardAcquisitionProgress.Loading;
        }

        return FinishMarketboardPass(input.SessionId);
    }

    private MarketboardAcquisitionProgress FinishMarketboardPass(Guid session)
    {
        if (_marketboardSettledDestination != null)
            return BeginMarketboardCleanup(session, keepBoardOpen: false);
        if (_marketboardHomeWorld == 0 || IsBackOnMarketboardHomeWorld())
            return MarketboardAcquisitionProgress.Complete;

        _marketboardReturnAttempted = true;
        var reason = Dalamud.PlayerState.ContentId != _marketboardCharacter
            ? "The character changed after the Market Board trip."
            : "Market Board travel integration is unavailable.";
        if (GatherBuddy.MarketboardTravel is { } travel
            && Dalamud.PlayerState.ContentId == _marketboardCharacter
            && travel.StartReturnHomeForCrafting(_marketboardHomeWorld, session, out reason))
            _marketboardReturnRequestId = travel.Coordinator.RequestId;
        else
            _marketboardReturnError = reason;

        return AdvanceMarketboardReturn(session);
    }

    private MarketboardAcquisitionProgress BeginMarketboardCleanup(Guid session, bool keepBoardOpen)
    {
        var reason = "Market Board travel integration is unavailable.";
        if (GatherBuddy.MarketboardTravel?.BeginCraftingPurchaseCleanup(session, out reason, keepBoardOpen) != true)
        {
            _marketboardStatus = $"Market Board cleanup could not start: {reason}";
            return MarketboardAcquisitionProgress.Failed;
        }
        _keepMarketboardOpenAfterCleanup = keepBoardOpen;
        _marketboardCleanupPending = true;
        _marketboardStatus = keepBoardOpen ? "Closing seller listings for the next item." : "Closing Market Board windows.";
        return MarketboardAcquisitionProgress.CleaningUp;
    }

    private MarketboardAcquisitionProgress AdvanceMarketboardReturn(Guid session)
    {
        var travel = GatherBuddy.MarketboardTravel;
        var coordinator = travel?.Coordinator;
        if (_marketboardReturnRequestId != Guid.Empty && coordinator?.RequestId == _marketboardReturnRequestId)
        {
            if (coordinator.State == MarketTravelState.Failed)
                _marketboardReturnError = coordinator.Status;
            else if (coordinator.BlocksAutomation)
            {
                _marketboardStatus = $"Returning to {coordinator.Destination?.WorldName}: {coordinator.Status}";
                return MarketboardAcquisitionProgress.Travelling;
            }
        }

        if (coordinator?.BlocksAutomation != true && IsBackOnMarketboardHomeWorld() && CanContinue(out _))
        {
            travel?.ReleaseCraftingPurchaseOwner(session, stopTravel: false);
            _marketboardReturnAttempted = false;
            _marketboardReturnRequestId = Guid.Empty;
            _marketboardReturnError = null;
            _marketboardStatus = "Back on the home world; refreshing inventory before continuing.";
            return MarketboardAcquisitionProgress.NeedsReconciliation;
        }

        _marketboardStatus = _marketboardReturnError is { } error
            ? $"Return home needs attention: {error} Settle or recover Lifestream travel and return to your home world to continue."
            : "Waiting for the original character to be ready on the home world.";
        return MarketboardAcquisitionProgress.Travelling;
    }

    private bool IsBackOnMarketboardHomeWorld()
        => Dalamud.ClientState.IsLoggedIn && Dalamud.PlayerState.ContentId == _marketboardCharacter
            && Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId == _marketboardHomeWorld;

    public bool ApproveMarketboardPurchase()
    {
        if (_marketboardProposal == null || _marketboardDestination == null || _marketboardApproved) return false;
        _marketboardApproved = true;
        _marketboardStatus = "Stack approved; preparing Market Board travel.";
        return true;
    }

    public void PauseMarketboard(Guid session)
    {
        _marketboardPaused = true;
        if (_marketboardAttemptActive && GatherBuddy.MarketboardTravel?.Coordinator.BlocksAutomation == true)
            GatherBuddy.MarketboardTravel.StopFollowup();
    }

    public void ResumeMarketboard(Guid session) => _marketboardPaused = false;

    internal bool SettleMarketboardForRunStop(Guid session, out bool certain, out string reason)
    {
        certain = true;
        reason = "Stopping the Vulcan queue.";
        _marketboardPaused = true;
        if (GatherBuddy.MarketboardTravel is not { } travel || !travel.OwnsPurchaseBoard(session))
        {
            certain = !_marketboardAttemptActive;
            return true;
        }
        travel.StopOwnedPurchaseFollowup(session);
        // Stopping the queue ends its Market Board run: abort the submitted Lifestream travel once, and end the guided
        // trace (unless a purchase was already submitted) so a restart isn't blocked by a stale capture.
        if (!_runStopTravelAborted)
        {
            _runStopTravelAborted = true;
            if (Lifestream.Enabled && Lifestream.IsBusy())
            {
                Lifestream.Abort();
                GatherBuddy.Log.Information($"[Vulcan Acquisition][{session}] Queue stopped; Lifestream travel aborted.");
            }
        }
        if (_marketboardAttemptActive)
            GatherBuddy.VulcanWindow?.StopMarketboardTraceBeforeSubmission("Queue stopped before a Market Board purchase was submitted.");
        if (travel.Coordinator.BlocksAutomation)
        {
            reason = travel.Coordinator.Status;
            return false;
        }
        if (_marketboardAttemptActive)
        {
            if (GatherBuddy.VulcanWindow?.TryTakeOwnedMarketboardPurchase(_marketboardOperationId, out var attempt) != true)
            {
                reason = "Waiting for the submitted Market Board stack to settle.";
                return false;
            }
            certain = attempt.Certain;
            _marketboardAttemptActive = false;
        }
        if (!_marketboardCleanupPending || _keepMarketboardOpenAfterCleanup)
        {
            if (!travel.BeginCraftingPurchaseCleanup(session, out reason))
            {
                certain = false;
                return true;
            }
            _marketboardCleanupPending = true;
            _keepMarketboardOpenAfterCleanup = false;
        }
        var cleanup = travel.TickCraftingPurchaseCleanup(session, out reason);
        if (cleanup == MarketboardPurchaseCleanupState.Waiting) return false;
        certain &= cleanup == MarketboardPurchaseCleanupState.Complete;
        _marketboardCleanupPending = false;
        _marketboardSettledDestination = null;
        _marketboardReturnAttempted = false;
        travel.ReleaseCraftingPurchaseOwner(session, stopTravel: false);
        return true;
    }

    public void CancelMarketboard(Guid session)
    {
        EndTimedFallback();
        if (_marketboardSettledDestination != null && !_marketboardAttemptActive)
            GatherBuddy.MarketboardTravel?.BeginCraftingPurchaseCleanup(session, out _);
        if (_marketboardAttemptActive || _marketboardReturnAttempted)
        {
            GatherBuddy.MarketboardTravel?.ReleaseCraftingPurchaseOwner(session, stopTravel: true);
            _marketboardAttemptActive = false;
            _marketboardReturnAttempted = false;
        }
        _marketboardProposal = null;
        _marketboardDestination = null;
        _marketboardApproved = false;
    }

    private static unsafe ulong GetCurrentGil()
    {
        var manager = InventoryManager.Instance();
        return manager == null ? 0 : manager->GetGil();
    }

    private static string GetItemName(uint itemId)
        => GatherBuddy.MarketboardService?.GetItemName(itemId) ?? $"Item {itemId}";

    public void Pause(Guid session) { if (Service.Execution.SessionId == session) Service.Execution.Pause(); }
    public void Resume(Guid session) { if (Service.Execution.SessionId == session) Service.Execution.Resume(); }
    public void Cancel(Guid session) { if (Service.Execution.SessionId == session) Service.Execution.Cancel(); }
}
