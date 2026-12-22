using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GatherBuddy.Marketboard;

internal enum MarketboardOrderPhase { Queued, Searching, Planning, Travelling, Reviewing, Settling, Cancelling, CleaningUp, Finished }
internal enum MarketboardOrderOutcome { Completed, PartiallyFulfilled, Cancelled, Failed, Uncertain }

internal sealed record MarketboardOrderContext(MarketCatalogItem Item, MarketboardOrderScope Scope, ulong MaximumGil);
internal sealed record MarketboardOrderPosition(string World, bool BoardOpen, ulong AvailableGil);
internal sealed record MarketboardOrderStack(string World, ulong ListingId, uint Quantity, ulong Gil);
internal sealed record MarketboardOrderView(
    Guid OperationId, MarketboardOrderPhase Phase, uint? ItemId, string? ItemName, string? Scope, string? Destination,
    bool IsHq, uint RequestedQuantity, uint ConfirmedQuantity, uint RemainingQuantity, uint ExtraQuantity,
    ulong ConfirmedGil, ulong EffectiveMaximumGil,
    string Message, MarketboardOrderOutcome? Outcome = null, string? ReasonCode = null, bool? CleanupSucceeded = null,
    IReadOnlyList<MarketboardOrderStack>? Stacks = null);

internal sealed record MarketboardOrderStackProgress(MarketboardOrderPhase Phase, string Message,
    MarketboardPurchaseAttempt? Attempt = null, bool TravelFailed = false);

internal interface IMarketboardOrderPort
{
    bool TryPrepare(Guid id, MarketboardOrderRequest request, out MarketboardOrderContext? context, out string code, out string reason);
    void RequestLookup(MarketboardOrderContext context);
    IReadOnlyList<MarketTargetStatus> Lookup(MarketboardOrderContext context);
    MarketboardOrderPosition? Observe();
    bool TryStartStack(Guid id, MarketTravelDestination destination, out string reason);
    MarketboardOrderStackProgress TickStack(Guid id, bool cancel);
    string? GetSubmissionConflict(Guid id);
    MarketboardPurchaseCleanupState Cleanup(Guid id, out string reason);
    void Release(Guid id);
}

/// <summary>Framework-thread purchase state machine. The cancellation/submission gate is shared with IPC callers.</summary>
internal sealed class MarketboardOrder
{
    private const int Cancelled = 1;
    private const int SubmissionAdmitted = 2;
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);
    private readonly IMarketboardOrderPort _port;
    private readonly Dictionary<string, MarketboardOfferHistory> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _skippedWorlds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MarketboardOrderStack> _stacks = [];
    private MarketboardOrderContext? _context;
    private MarketboardOrderView _view;
    private int _submissionGate;
    private string? _submissionConflict;
    private TimeSpan _lookupDeadline;
    private MarketListing[] _lookupOffers = [];
    private MarketListing? _plannedStack;
    private string? _lastBoardWorld;
    private MarketboardOrderOutcome? _finishOutcome;
    private string _finishCode = string.Empty;
    private string _finishMessage = string.Empty;
    private int _consecutiveMisses;
    private uint _confirmedQuantity;
    private ulong _confirmedGil;

    public MarketboardOrder(MarketboardOrderRequest request, IMarketboardOrderPort port, bool fromCommand = false)
    {
        Request = request;
        FromCommand = fromCommand;
        _port = port;
        _view = MakeView(MarketboardOrderPhase.Queued, "Waiting for the Market Board purchase to start.");
    }

    public Guid Id { get; } = Guid.NewGuid();
    public MarketboardOrderRequest Request { get; }
    public bool FromCommand { get; }
    public event Action<MarketboardOrderView>? Finished;
    public MarketboardOrderView View => Volatile.Read(ref _view);
    public bool CancelRequested => (Volatile.Read(ref _submissionGate) & Cancelled) != 0;
    public void Cancel() => Interlocked.Or(ref _submissionGate, Cancelled);
    private bool AdmitSubmission()
    {
        if (Volatile.Read(ref _submissionGate) != 0) return false;
        _submissionConflict ??= _port.GetSubmissionConflict(Id);
        return _submissionConflict == null && Interlocked.CompareExchange(ref _submissionGate, SubmissionAdmitted, 0) == 0;
    }
    private uint Remaining => _confirmedQuantity >= Request.Quantity ? 0 : Request.Quantity - _confirmedQuantity;

    public void Tick(TimeSpan now)
    {
        if (View.Outcome != null) return;
        try
        {
            if (_finishOutcome != null)
            {
                TickCleanup();
                return;
            }
            if (_plannedStack != null)
            {
                TickStack();
                return;
            }
            if (CancelRequested)
            {
                Stop(MarketboardOrderOutcome.Cancelled, "Cancelled", "Purchase cancelled.");
                return;
            }
            if (_context == null)
            {
                if (!_port.TryPrepare(Id, Request, out _context, out var code, out var reason))
                {
                    Stop(MarketboardOrderOutcome.Failed, code, reason);
                    return;
                }
                _port.RequestLookup(_context!);
                _lookupDeadline = now + LookupTimeout;
                Publish(MarketboardOrderPhase.Searching, $"Searching {_context!.Scope.Lookup.Label} for {_context.Item.Name}.");
                return;
            }
            if (View.Phase == MarketboardOrderPhase.Searching && !ReadLookup(now)) return;
            if (View.Phase == MarketboardOrderPhase.CleaningUp && !TickCleanup()) return;

            PlanNextStack(_context);
        }
        catch (Exception ex)
        {
            var mayHaveSubmitted = (Volatile.Read(ref _submissionGate) & SubmissionAdmitted) != 0;
            Cancel();
            _plannedStack = null;
            var reason = $"Market Board operation failed: {ex.GetBaseException().Message}";
            if (_finishOutcome != null)
                Finish(cleanupSucceeded: false, cleanupMessage: reason);
            else
                Stop(mayHaveSubmitted ? MarketboardOrderOutcome.Uncertain : FailureOutcome(), "OperationError", reason);
        }
    }

    private bool ReadLookup(TimeSpan now)
    {
        var snapshots = _port.Lookup(_context!);
        if (snapshots.Any(snapshot => snapshot.Pending) && now < _lookupDeadline) return false;
        if (snapshots.Count != _context!.Scope.Lookup.Targets.Count
            || snapshots.Any(snapshot => snapshot.Pending || snapshot.Data == null || snapshot.Error != null || snapshot.Stale))
        {
            Stop(MarketboardOrderOutcome.Failed, "IncompleteSearch", "Market Board search did not complete for the entire scope.");
            return false;
        }

        var worlds = _context.Scope.Worlds.Select(world => world.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownIds = new HashSet<ulong>();
        _lookupOffers = snapshots.SelectMany(snapshot => snapshot.Data!.Listings)
            .Where(offer => worlds.Contains(offer.WorldName) && offer.IsHq == Request.IsHq
                && offer.Quantity > 0 && offer.PricePerUnit > 0
                && (offer.ListingId == 0 || knownIds.Add(offer.ListingId))).ToArray();
        Publish(MarketboardOrderPhase.Planning, "Evaluating whole stacks.");
        return true;
    }

    private void PlanNextStack(MarketboardOrderContext context)
    {
        var position = _port.Observe();
        if (position == null)
        {
            Stop(FailureOutcome(), "ContextChanged", "Original character or live gil balance is unavailable.");
            return;
        }
        var budget = Math.Min(context.MaximumGil - _confirmedGil, position.AvailableGil);
        var offers = _lookupOffers.GroupBy(offer => offer.WorldName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var candidates = context.Scope.Worlds.Where(world => !_skippedWorlds.Contains(world.Name))
            .SelectMany(world => History(world.Name).Merge(offers.GetValueOrDefault(world.Name) ?? []));
        if (!MarketboardShortagePlanner.TryPlanRoute(Remaining, Request.IsHq, budget, candidates, position.World,
                homeWorld: null, position.BoardOpen, fewerStopsPremium: 0, liveReplacementWorld: null, stayPremium: 0,
                out var route, out var reason, listingCostOnly: true))
        {
            Stop(FailureOutcome(), "NoCoveringPlan", reason);
            return;
        }

        var plan = route!.Plan;
        var next = plan.Stacks[0];
        if (_lastBoardWorld != null && !string.Equals(_lastBoardWorld, next.WorldName, StringComparison.OrdinalIgnoreCase))
        {
            Publish(MarketboardOrderPhase.CleaningUp, $"Closing the Market Board before travelling to {next.WorldName}.");
            return;
        }

        var world = context.Scope.Worlds.First(world => string.Equals(world.Name, next.WorldName, StringComparison.OrdinalIgnoreCase));
        // A replacement may use unspent slack, while retaining enough for the other planned stacks.
        var ceiling = budget - (plan.EstimatedGil - next.StackTotalWithTax);
        var history = History(world.Name);
        var authorization = new MarketboardPurchaseAuthorization((uint)next.Quantity, MaximumUnitPrice: 0, GilCap: budget,
            MaximumStackTotal: ceiling)
        {
            CanSubmit = AdmitSubmission,
            SubmissionRefusedReason = "Standalone purchase cancelled or no longer authorized.",
            UnavailableListingIds = history.UnavailableListingIds.Concat(_stacks
                .Where(stack => stack.ListingId != 0 && string.Equals(stack.World, world.Name, StringComparison.OrdinalIgnoreCase))
                .Select(stack => stack.ListingId)).ToHashSet(),
        };
        var destination = world.Destination(context.Item, Request.IsHq) with { PurchaseAuthorization = authorization };
        Publish(MarketboardOrderPhase.Travelling, $"Plan: {plan.PlannedQuantity:N0} for {plan.EstimatedGil:N0} estimated gil "
            + $"({budget:N0} gil available for this plan); next {next.Quantity:N0} on {world.Name}.", world.Name);
        if (CancelRequested) return;
        if (!_port.TryStartStack(Id, destination, out reason))
        {
            Stop(FailureOutcome(), "TravelRejected", reason);
            return;
        }
        _plannedStack = next;
        _lastBoardWorld = world.Name;
    }

    private void TickStack()
    {
        var next = _plannedStack!;
        var progress = _port.TickStack(Id, CancelRequested);
        if (progress.TravelFailed)
        {
            _plannedStack = null;
            var mayHaveSubmitted = (Volatile.Read(ref _submissionGate) & SubmissionAdmitted) != 0;
            Stop(mayHaveSubmitted ? MarketboardOrderOutcome.Uncertain
                : CancelRequested ? MarketboardOrderOutcome.Cancelled : FailureOutcome(), "TravelFailed", progress.Message);
            return;
        }
        if (progress.Attempt is not { } attempt)
        {
            Publish(CancelRequested ? MarketboardOrderPhase.Cancelling : progress.Phase, progress.Message, next.WorldName);
            return;
        }

        _plannedStack = null;
        var submissionAdmitted = (Interlocked.And(ref _submissionGate, ~SubmissionAdmitted) & SubmissionAdmitted) != 0;
        if (!attempt.Certain)
        {
            Stop(MarketboardOrderOutcome.Uncertain, "UncertainPurchase", attempt.Reason);
            return;
        }

        if (attempt.CongestedWorldId != 0)
        {
            var scopeWorlds = _context!.Scope.Worlds;
            if (submissionAdmitted || attempt.Purchased || attempt.Quantity != 0 || attempt.TotalGil != 0
                || !scopeWorlds.Any(world => world.Id == attempt.CongestedWorldId
                    && string.Equals(world.Name, next.WorldName, StringComparison.OrdinalIgnoreCase)))
            {
                Stop(MarketboardOrderOutcome.Uncertain, "InvalidSettlement", "Congestion did not match the active unsubmitted purchase.");
                return;
            }

            _skippedWorlds.Add(next.WorldName);
            _lastBoardWorld = null; // No board was reached on this visit.
            if (!CancelRequested && scopeWorlds.All(world => _skippedWorlds.Contains(world.Name)))
                Stop(FailureOutcome(), "WorldCongested", attempt.Reason);
            else
                Publish(MarketboardOrderPhase.Planning, attempt.Reason);
            return;
        }

        if (!attempt.Purchased && !CancelRequested && _submissionConflict is { } conflict)
        {
            Stop(FailureOutcome(), "Busy", conflict);
            return;
        }

        var history = History(next.WorldName);
        if (attempt.Purchased)
        {
            if (attempt.ItemId != _context!.Item.ItemId || attempt.Quantity != (uint)next.Quantity || attempt.TotalGil == 0
                || attempt.TotalGil > _context.MaximumGil - _confirmedGil || attempt.Quantity > uint.MaxValue - _confirmedQuantity)
            {
                Stop(MarketboardOrderOutcome.Uncertain, "InvalidSettlement", "Confirmed purchase does not match the active plan.");
                return;
            }
            _confirmedQuantity += attempt.Quantity;
            _confirmedGil += attempt.TotalGil;
            var listing = attempt.PurchasedListing ?? next;
            history.Purchase(listing);
            _stacks.Add(new(next.WorldName, listing.ListingId, attempt.Quantity, attempt.TotalGil));
            _consecutiveMisses = 0;
            if (Remaining == 0)
            {
                Stop(MarketboardOrderOutcome.Completed, "TargetMet", $"Bought {_confirmedQuantity:N0} for {_confirmedGil:N0} gil.");
                return;
            }
        }
        else if (attempt.UnavailableListingId != 0 && attempt.ReplacementOffers is { } refreshed)
        {
            history.MarkUnavailable(attempt.UnavailableListingId, refreshed.Where(offer => offer.IsHq == Request.IsHq).ToArray());
        }
        else if (attempt.ReplacementOffers is { } alternatives)
        {
            history.Reject(next, alternatives);
        }
        else
        {
            _skippedWorlds.Add(next.WorldName);
        }

        if (!attempt.Purchased && ++_consecutiveMisses >= 12 && !CancelRequested)
        {
            Stop(FailureOutcome(), "ListingsUnstable", "Stopped after repeated live listing changes.");
            return;
        }
        Publish(MarketboardOrderPhase.Planning, attempt.Reason);
    }

    private MarketboardOfferHistory History(string world)
    {
        if (!_history.TryGetValue(world, out var history))
            _history.Add(world, history = new MarketboardOfferHistory());
        return history;
    }

    private MarketboardOrderOutcome FailureOutcome()
        => _confirmedQuantity == 0 ? MarketboardOrderOutcome.Failed : MarketboardOrderOutcome.PartiallyFulfilled;

    private void Stop(MarketboardOrderOutcome outcome, string code, string message)
    {
        _finishOutcome = outcome;
        _finishCode = code;
        _finishMessage = message;
        Publish(MarketboardOrderPhase.CleaningUp, message);
        TickCleanup();
    }

    private bool TickCleanup()
    {
        var cleanup = _port.Cleanup(Id, out var reason);
        if (cleanup == MarketboardPurchaseCleanupState.Waiting)
        {
            Publish(MarketboardOrderPhase.CleaningUp, reason);
            return false;
        }
        if (_finishOutcome != null)
        {
            Finish(cleanup == MarketboardPurchaseCleanupState.Complete, reason);
            return false;
        }
        if (cleanup != MarketboardPurchaseCleanupState.Complete)
        {
            _finishOutcome = FailureOutcome();
            _finishCode = "CleanupFailed";
            _finishMessage = "Could not settle the board before switching worlds.";
            Finish(cleanupSucceeded: false, cleanupMessage: reason);
            return false;
        }
        _lastBoardWorld = null;
        Publish(MarketboardOrderPhase.Planning, "Market Board closed; checking the next stack.");
        return true;
    }

    private void Finish(bool cleanupSucceeded, string cleanupMessage)
    {
        _port.Release(Id);
        var message = cleanupSucceeded ? _finishMessage : $"{_finishMessage} Cleanup: {cleanupMessage}";
        Volatile.Write(ref _view, MakeView(MarketboardOrderPhase.Finished, message) with
        {
            Outcome = _finishOutcome, ReasonCode = _finishCode, CleanupSucceeded = cleanupSucceeded, Stacks = _stacks.ToArray(),
        });
        Finished?.Invoke(_view);
    }

    private MarketboardOrderView MakeView(MarketboardOrderPhase phase, string message, string? destination = null)
        => new(Id, phase, _context?.Item.ItemId, _context?.Item.Name, _context?.Scope.Lookup.Label, destination, Request.IsHq,
            Request.Quantity, _confirmedQuantity, Remaining, _confirmedQuantity > Request.Quantity ? _confirmedQuantity - Request.Quantity : 0,
            _confirmedGil, _context?.MaximumGil ?? Request.MaximumGil, message);

    private void Publish(MarketboardOrderPhase phase, string message, string? destination = null)
        => Volatile.Write(ref _view, MakeView(phase, message, destination));
}
