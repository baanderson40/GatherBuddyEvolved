using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

public enum CraftingAcquisitionState
{
    Planning, WaitingForVendorData, Purchasing, WaitingForCleanup, PlanningMarketboard,
    AwaitingMarketboardApproval, MarketboardTravel, MarketboardPurchasing, MarketboardCleanup, ReadyForGather, Failed, Cancelled,
    Hunting
}

public enum MarketboardAcquisitionProgress { NotRequired, Loading, AwaitingApproval, Travelling, Purchasing, CleaningUp, NeedsReconciliation, Complete, Failed }
public sealed record MarketboardPurchaseProposal(uint ItemId, string ItemName, string WorldName, bool IsHq,
    uint Quantity, ulong MaximumStackTotal, ulong EstimatedPlanTotal, uint RemainingShortage);

public interface ICraftingAcquisitionPort
{
    MaterialAcquisitionPlanningInput? Capture(Guid session, ResolvedVendorPurchasePolicy policy, bool allowPurchasing);
    TransientVendorStartResult StartPurchases(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan,
        Dictionary<uint, uint> inventoryTargets);
    TransientVendorState PurchaseState { get; }
    TransientVendorResult? PurchaseResult { get; }
    string PurchaseStatus { get; }
    IReadOnlyList<MobDropSource> FollowupSources => [MobDropSource.MarketBoard];
    MaterialAcquisitionPlanningInput? CaptureGemstones(Guid session, ResolvedVendorPurchasePolicy policy, bool allowPurchasing)
        => Capture(session, policy, allowPurchasing);
    bool MobHuntActive => false;
    string MobHuntStatus => string.Empty;
    bool TryStartMobHunt(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan) => false;
    void StopMobHunt(Guid session) { }
    bool MarketboardPurchasesEnabled => false;
    string MarketboardPurchaseStatus => string.Empty;
    MarketboardPurchaseProposal? MarketboardProposal => null;
    MarketboardAcquisitionProgress AdvanceMarketboard(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan)
        => MarketboardAcquisitionProgress.NotRequired;
    bool ApproveMarketboardPurchase() => false;
    void PauseMarketboard(Guid session) { }
    void ResumeMarketboard(Guid session) { }
    void CancelMarketboard(Guid session) { }
    bool CanContinue(out string reason);
    void Pause(Guid session);
    void Resume(Guid session);
    void Cancel(Guid session);
}

/// <summary>One purchase pass, followed by fresh inventory reconciliation. Never starts gathering/crafting itself.</summary>
public sealed class CraftingAcquisitionCoordinator
{
    public static readonly TimeSpan DataTimeout = TimeSpan.FromSeconds(30);
    private readonly ICraftingAcquisitionPort _port;
    private readonly ResolvedVendorPurchasePolicy _policy;
    private DateTime _waitingSince;
    private DateTime _nextCapture;
    private DateTime? _pausedAt;
    private bool _startedPurchases;
    private bool _reconciling;
    private MaterialAcquisitionPlanningInput? _marketboardInput;
    private MaterialAcquisitionPlan? _marketboardPlan;
    private bool _marketboardNeedsCapture;
    private IReadOnlyList<MobDropSource> _followupSources;
    private int _followupIndex;
    private bool _gemstonePass;
    private Guid _gemstoneSession;
    public Guid SessionId { get; }
    internal Guid VendorSessionId => _gemstonePass ? _gemstoneSession : SessionId;
    public CraftingAcquisitionState State { get; private set; } = CraftingAcquisitionState.Planning;
    public string Status { get; private set; } = "Planning material acquisition";
    public MaterialAcquisitionPlan? PurchasePlan { get; private set; }
    public MaterialAcquisitionPlanningInput? PurchaseInput { get; private set; }
    public MaterialAcquisitionPlanningInput? FinalInput { get; private set; }
    public MaterialAcquisitionPlan? FinalPlan { get; private set; }
    public MarketboardPurchaseProposal? MarketboardProposal => _port.MarketboardProposal;
    public string? PurchaseFailureReason { get; private set; }

    public CraftingAcquisitionCoordinator(Guid session, ResolvedVendorPurchasePolicy policy,
        ICraftingAcquisitionPort port, DateTime now)
    {
        if (session == Guid.Empty) throw new ArgumentException("A crafting acquisition session is required.", nameof(session));
        SessionId = session;
        _policy = policy;
        _port = port;
        _followupSources = port.FollowupSources;
        _waitingSince = now;
    }

    internal void BeginTimedFallback(DateTime now)
    {
        _reconciling = true;
        _followupSources = [MobDropSource.MarketBoard];
        _followupIndex = 0;
        _marketboardNeedsCapture = true;
        _waitingSince = _nextCapture = now;
        State = CraftingAcquisitionState.PlanningMarketboard;
        Status = "Checking Market Board fallback for timed-node shortages.";
    }

    public void Tick(DateTime now)
    {
        if (_pausedAt.HasValue || State is CraftingAcquisitionState.ReadyForGather or CraftingAcquisitionState.Failed or CraftingAcquisitionState.Cancelled) return;
        try
        {
            if (State == CraftingAcquisitionState.Hunting)
            {
                Status = _port.MobHuntStatus;
                if (_port.MobHuntActive) return;
                _waitingSince = _nextCapture = now;
                State = CraftingAcquisitionState.Planning;
            }
            if ((State is CraftingAcquisitionState.PlanningMarketboard
                    or CraftingAcquisitionState.AwaitingMarketboardApproval
                    or CraftingAcquisitionState.MarketboardTravel
                    or CraftingAcquisitionState.MarketboardPurchasing
                    or CraftingAcquisitionState.MarketboardCleanup)
                && !_marketboardNeedsCapture
                && _marketboardInput != null && _marketboardPlan != null)
            {
                var marketboardProgress = _port.AdvanceMarketboard(_marketboardInput, _marketboardPlan);
                Status = _port.MarketboardPurchaseStatus;
                switch (marketboardProgress)
                {
                    case MarketboardAcquisitionProgress.Loading:
                        State = CraftingAcquisitionState.PlanningMarketboard;
                        return;
                    case MarketboardAcquisitionProgress.AwaitingApproval:
                        State = CraftingAcquisitionState.AwaitingMarketboardApproval;
                        return;
                    case MarketboardAcquisitionProgress.Travelling:
                        State = CraftingAcquisitionState.MarketboardTravel;
                        return;
                    case MarketboardAcquisitionProgress.Purchasing:
                        State = CraftingAcquisitionState.MarketboardPurchasing;
                        return;
                    case MarketboardAcquisitionProgress.CleaningUp:
                        State = CraftingAcquisitionState.MarketboardCleanup;
                        return;
                    case MarketboardAcquisitionProgress.NeedsReconciliation:
                        // A confirmed receipt invalidates the previous inventory snapshot.
                        // Give inventory a fresh bounded window after travel has finished.
                        _waitingSince = now;
                        _nextCapture = now;
                        _marketboardNeedsCapture = true;
                        State = CraftingAcquisitionState.PlanningMarketboard;
                        return;
                    case MarketboardAcquisitionProgress.Failed:
                        Fail(_port.MarketboardPurchaseStatus);
                        return;
                    case MarketboardAcquisitionProgress.Complete:
                    case MarketboardAcquisitionProgress.NotRequired:
                        _marketboardInput = null;
                        _marketboardPlan = null;
                        _followupIndex++;
                        break;
                }
            }

            if (_startedPurchases && !_reconciling)
            {
                Status = _port.PurchaseStatus;
                State = _port.PurchaseState is TransientVendorState.CleaningUp or TransientVendorState.CleanupBlocked
                    ? CraftingAcquisitionState.WaitingForCleanup : CraftingAcquisitionState.Purchasing;
                if (_port.PurchaseState != TransientVendorState.Finished) return;
                var result = _port.PurchaseResult;
                if (result == null || result.SessionId != VendorSessionId)
                { Fail("Vendor result did not match the owning crafting session"); return; }
                if (!result.AccountingCertain || !result.CleanupSucceeded)
                { Fail("Vendor accounting or cleanup uncertain; reconcile manually before continuing"); return; }
                if (result.Completion == MaterialAcquisitionCompletion.Cancelled)
                { State = CraftingAcquisitionState.Cancelled; Status = "Material purchasing cancelled; crafting not advanced"; return; }
                if (result.Completion != MaterialAcquisitionCompletion.Completed)
                    PurchaseFailureReason = string.Join("; ", result.Allocations.Where(a => a.RemainingQuantity > 0).Select(a => a.Message).Distinct());
                _reconciling = true;
                _waitingSince = now;
                _nextCapture = now;
            }
            if (now < _nextCapture) return;
            _nextCapture = now.AddMilliseconds(500);
            var expired = now - _waitingSince >= DataTimeout;
            var allowPurchasing = !_reconciling && !expired;
            var input = _gemstonePass
                ? _port.CaptureGemstones(VendorSessionId, _policy, allowPurchasing)
                : _port.Capture(SessionId, _policy, allowPurchasing);
            if (input == null)
            {
                if (expired) Fail("Player inventory unavailable for acquisition reconciliation");
                else { State = CraftingAcquisitionState.WaitingForVendorData; Status = "Waiting for player inventory"; }
                return;
            }
            if (input.SessionId != VendorSessionId) { Fail("Acquisition capture belongs to another session"); return; }
            if (!_reconciling && !_gemstonePass) PurchaseInput = input;
            var plan = MaterialAcquisitionPlanner.Plan(input);
            if (plan.Status == AcquisitionPlanningStatus.WaitingForVendorData)
            { State = CraftingAcquisitionState.WaitingForVendorData; Status = "Waiting for vendor caches (30 second limit)"; return; }
            if (!_reconciling)
            {
                if (!_gemstonePass && (!expired || PurchasePlan == null)) PurchasePlan = plan;
                if (expired) PurchaseFailureReason ??= "Vendor data or purchase availability timed out; no further purchase attempt made.";
                if (plan.Allocations.Count > 0)
                {
                    var start = _port.StartPurchases(input, plan, BuildInventoryTargets(input, plan));
                    Status = $"Vendor purchase start: {start}. {_port.PurchaseStatus}";
                    if (start != TransientVendorStartResult.Started) PurchaseFailureReason = Status;
                    if (start == TransientVendorStartResult.Started)
                    { PurchaseFailureReason = null; _startedPurchases = true; State = CraftingAcquisitionState.Purchasing; return; }
                    if (!expired && start is TransientVendorStartResult.Unavailable or TransientVendorStartResult.Busy)
                    { State = CraftingAcquisitionState.WaitingForVendorData; return; }
                    if (start == TransientVendorStartResult.InvalidBatch)
                    { Fail("Invalid transient purchase batch; crafting not advanced"); return; }
                }
                // Re-capture with purchases disabled: even a failed/partial offer is attempted at most once.
                _reconciling = true;
                _waitingSince = now;
                _nextCapture = now;
                return;
            }
            if (_gemstonePass)
            {
                _gemstonePass = _startedPurchases = false;
                _nextCapture = now;
                return; // Restore the main session for Hunter, Market Board, and final reconciliation.
            }
            while (_followupIndex < _followupSources.Count)
            {
                var source = _followupSources[_followupIndex];
                if (source == MobDropSource.BicolorGemstones)
                {
                    _followupIndex++;
                    _gemstoneSession = Guid.NewGuid();
                    _gemstonePass = true;
                    _reconciling = false;
                    _startedPurchases = false;
                    _waitingSince = _nextCapture = now;
                    State = CraftingAcquisitionState.Planning;
                    Status = "Checking remaining Bicolor Gemstone exchanges.";
                    return;
                }
                if (source == MobDropSource.Hunter)
                {
                    if (_port.TryStartMobHunt(input, plan))
                    {
                        State = CraftingAcquisitionState.Hunting;
                        Status = _port.MobHuntStatus;
                        return;
                    }
                    _followupIndex++;
                    continue;
                }
                if (!_port.MarketboardPurchasesEnabled)
                {
                    _followupIndex++;
                    continue;
                }
                _marketboardInput = input;
                _marketboardPlan = plan;
                _marketboardNeedsCapture = false;
                var progress = _port.AdvanceMarketboard(input, plan);
                Status = _port.MarketboardPurchaseStatus;
                switch (progress)
                {
                    case MarketboardAcquisitionProgress.Loading:
                        State = CraftingAcquisitionState.PlanningMarketboard;
                        return;
                    case MarketboardAcquisitionProgress.AwaitingApproval:
                        State = CraftingAcquisitionState.AwaitingMarketboardApproval;
                        return;
                    case MarketboardAcquisitionProgress.Travelling:
                        State = CraftingAcquisitionState.MarketboardTravel;
                        return;
                    case MarketboardAcquisitionProgress.Purchasing:
                        State = CraftingAcquisitionState.MarketboardPurchasing;
                        return;
                    case MarketboardAcquisitionProgress.CleaningUp:
                        State = CraftingAcquisitionState.MarketboardCleanup;
                        return;
                    case MarketboardAcquisitionProgress.NeedsReconciliation:
                        _waitingSince = now;
                        _nextCapture = now;
                        State = CraftingAcquisitionState.PlanningMarketboard;
                        return;
                    case MarketboardAcquisitionProgress.Failed:
                        Fail(_port.MarketboardPurchaseStatus);
                        return;
                    case MarketboardAcquisitionProgress.Complete:
                    case MarketboardAcquisitionProgress.NotRequired:
                        _marketboardInput = null;
                        _marketboardPlan = null;
                        _followupIndex++;
                        break;
                }
            }
            if (!_port.CanContinue(out var reason)) { Fail(reason); return; }
            FinalInput = input;
            FinalPlan = plan;
            State = CraftingAcquisitionState.ReadyForGather;
            Status = $"Acquisition reconciled; gather={plan.Materials.Count(m => m.GatheringDemand.Total > 0)} types; unresolved={plan.Materials.Count(m => m.UnresolvedDemand.Total > 0)} types";
        }
        catch (Exception ex)
        {
            if (_startedPurchases) _port.Cancel(VendorSessionId);
            _port.CancelMarketboard(SessionId);
            _port.StopMobHunt(SessionId);
            Fail($"Acquisition failed: {ex.Message}");
        }
    }

    public static Dictionary<uint, uint> BuildInventoryTargets(MaterialAcquisitionPlanningInput input, MaterialAcquisitionPlan plan)
        => plan.Allocations.GroupBy(a => a.ItemId).ToDictionary(g => g.Key, g =>
        {
            var owned = input.Inventory.GetValueOrDefault(g.Key);
            var output = g.Aggregate(0u, (sum, allocation) => checked(sum + allocation.RequestedOutputQuantity));
            var demand = plan.Materials.Single(m => m.ItemId == g.Key).DemandAfterInventory;
            var compatible = checked((uint)(demand.Total - demand.RequiredHQ));
            return checked((uint)owned.NQ + (uint)owned.HQ + Math.Min(output, compatible));
        });

    public Dictionary<uint, int> BuildGatherTargets()
    {
        if (FinalInput == null || FinalPlan == null) throw new InvalidOperationException("Acquisition has not reconciled.");
        // The gather bridge compares NQ bag counts. HQ already satisfied compatible demand in the planner.
        return FinalPlan.Materials.Where(m => m.GatheringDemand.Total > 0).ToDictionary(m => m.ItemId,
            m => checked(FinalInput.Inventory.GetValueOrDefault(m.ItemId).NQ + m.GatheringDemand.Total));
    }

    public void Pause(DateTime now)
    {
        if (_pausedAt.HasValue) return;
        _pausedAt = now;
        if (_startedPurchases) _port.Pause(VendorSessionId);
        _port.PauseMarketboard(SessionId);
        _port.StopMobHunt(SessionId);
    }
    public void Resume(DateTime now)
    {
        if (_pausedAt is not { } since) return;
        _waitingSince += now - since;
        _pausedAt = null;
        if (_startedPurchases) _port.Resume(VendorSessionId);
        _port.ResumeMarketboard(SessionId);
    }
    public void Cancel()
    {
        if (_startedPurchases) _port.Cancel(VendorSessionId);
        _port.CancelMarketboard(SessionId);
        _port.StopMobHunt(SessionId);
        State = CraftingAcquisitionState.Cancelled;
        Status = "Material acquisition cancelled; no gathering/crafting transition authorized";
    }
    private void Fail(string reason) { State = CraftingAcquisitionState.Failed; Status = reason; }

    public bool ApproveMarketboardPurchase()
        => State == CraftingAcquisitionState.AwaitingMarketboardApproval && _port.ApproveMarketboardPurchase();
}
