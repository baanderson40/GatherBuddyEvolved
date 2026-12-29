using System;
using System.Collections.Generic;

namespace GatherBuddy.Marketboard;

public static class MarketTravelConflictPolicy
{
    // AutoRetainer.IsBusy includes Lifestream.IsBusy. Once our travel owns movement,
    // aggregate busy is not evidence of independent AR activity. Only standalone
    // orders may pass verified suppression for an enabled MultiMode.
    public static bool AutoRetainerBlocks(bool ownsTravel, bool multiMode, bool aggregateBusy, bool? suppressed = null)
        => multiMode && suppressed != true || !ownsTravel && aggregateBusy;

}

public enum MarketTravelState { Idle, Validating, ChangingWorld, WaitingForReadiness, GoingToMarketboard, StoppingFollowup, Complete, Failed, SettlingCongestion }
public enum MarketboardPurchaseCleanupState { None, Waiting, Complete, Failed }
public sealed record MarketboardPurchaseAuthorization(uint Quantity, uint MaximumUnitPrice, ulong? GilCap,
    ulong? MaximumStackTotal = null)
{
    internal bool Announce { get; init; } // Manual and crafting purchases announce their own start/result in chat.
    internal Func<bool>? CanSubmit { get; init; }
    internal string? SubmissionRefusedReason { get; init; }
    internal IReadOnlySet<ulong>? UnavailableListingIds { get; init; }
    public bool Matches(uint quantity, uint unitPrice, uint tax)
        => quantity == Quantity && (MaximumStackTotal is { } total
            ? (ulong)quantity * unitPrice + tax <= total
            : unitPrice <= MaximumUnitPrice);
}
public sealed record MarketboardPurchaseAttempt(Guid OperationId, bool Purchased, bool Certain, uint ItemId,
    uint Quantity, ulong TotalGil, string Reason, IReadOnlyList<MarketListing>? ReplacementOffers = null)
{
    public MarketListing? PurchasedListing { get; init; }
    internal ulong UnavailableListingId { get; init; }
    internal uint CongestedWorldId { get; init; }
}
public sealed record MarketTravelDestination(uint WorldId, string WorldName, string DataCenter, uint ItemId, string ItemName, bool IsHq,
    MarketboardPurchaseAuthorization? PurchaseAuthorization = null);
/// <param name="NotReadyReason">Why <paramref name="Ready"/> is false (first blocker found), or null.</param>
/// <param name="NotReadyTransient">The blocker clears on its own (combat, zoning, navigation settling) rather than needing the player.</param>
public sealed record MarketTravelObservation(ulong ContentId, uint HomeWorldId, uint WorldId, bool Ready, bool Busy, bool MarketboardOpen,
    string? NotReadyReason = null, bool NotReadyTransient = false);

public enum MarketTravelStartGateDecision { Proceed, Wait, TimedOut }

/// <summary>
/// Preflight attempts for an authorized purchase blocked by transient conditions: now, 10 s later, then 20 s after that.
/// The schedule belongs to the purchase proposal; a changing blocker doesn't refill it. A clear check or a new proposal resets it.
/// </summary>
public sealed class MarketTravelStartGate
{
    public static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)];
    public static int MaxAttempts => RetryDelays.Length + 1;
    public int Attempts { get; private set; }
    public TimeSpan NextAttemptAt { get; private set; }
    public bool Waiting => Attempts > 0;

    /// <summary>Whether the next preflight check is due (always on the first attempt).</summary>
    public bool Due(TimeSpan now) => Attempts == 0 || now >= NextAttemptAt;

    public MarketTravelStartGateDecision Check(bool transientlyBlocked, TimeSpan now)
    {
        if (!transientlyBlocked)
        {
            Reset();
            return MarketTravelStartGateDecision.Proceed;
        }
        Attempts++;
        if (Attempts >= MaxAttempts)
        {
            Reset();
            return MarketTravelStartGateDecision.TimedOut;
        }
        NextAttemptAt = now + RetryDelays[Attempts - 1];
        return MarketTravelStartGateDecision.Wait;
    }

    public void Reset()
    {
        Attempts = 0;
        NextAttemptAt = TimeSpan.Zero;
    }
}

/// <summary>When a guided purchase review that timed out before seller results opened may search again.</summary>
public static class MarketboardSearchRetryPolicy
{
    public const int MaxRetries = 1;

    /// <param name="retries">Search retries already used by this review.</param>
    /// <param name="sellerResultsSeen">The seller-results window opened; that review needs the player, not a new search.</param>
    public static bool CanRetry(int retries, bool sellerResultsSeen, bool onDestinationWorld, bool boardOpen)
        => retries < MaxRetries && !sellerResultsSeen && onDestinationWorld && boardOpen;
}

public interface IMarketTravelPort
{
    void VerifyAvailable();
    MarketTravelObservation Observe();
    string? ConflictReason { get; }
    bool CanVisit(MarketTravelDestination destination);
    bool ChangeWorld(uint worldId);
    void AbortWorldVisit();
    void GoToMarketboard();
    bool TrySearchItem(MarketTravelDestination destination, out string reason);
    void Log(string message);
    void Notify(string message, bool error);
}

/// <summary>Observation-based travel. Only aborts an owned world visit after confirmed congestion.</summary>
public sealed class MarketboardTravelCoordinator
{
    private readonly IMarketTravelPort _port;
    private ulong _character;
    private uint _homeWorld;
    private uint _originWorld;
    private TimeSpan _deadline, _ackDeadline;
    private TimeSpan? _readySince;
    private bool _sawBusy;
    private bool _submitted;
    private bool _returningHome;
    private TimeSpan? _worldChangeRetryAt;
    public static readonly TimeSpan WorldChangeRetryDelay = TimeSpan.FromSeconds(10);
    private bool _congestionReported;
    private bool _congestionAbortSent;
    private bool _worldVisitBecameIdle;
    private string? _stopReason;
    private const uint WorldVisitCongestionLogMessageId = 9427;
    public MarketTravelState State { get; private set; }
    public MarketTravelState? FailedStage { get; private set; }
    public MarketTravelDestination? Destination { get; private set; }
    public bool SearchStarted { get; private set; }
    internal uint SettledCongestedWorldId { get; private set; }
    public Guid RequestId { get; private set; }
    public bool BlocksAutomation { get; private set; }
    public string Status { get; private set; } = "No marketboard travel requested.";
    public MarketTravelObservation? LastObservation { get; private set; }

    public MarketboardTravelCoordinator(IMarketTravelPort port) => _port = port;

    public bool CanStart(MarketTravelDestination destination, out string reason)
        => CanStart(destination, out reason, out _);

    /// <param name="transient">The failure is a readiness blocker expected to clear on its own (worth a short wait).</param>
    public bool CanStart(MarketTravelDestination destination, out string reason, out bool transient)
    {
        reason = string.Empty;
        transient = false;
        try
        {
            if (BlocksAutomation) throw new InvalidOperationException("Finish or recover the existing marketboard travel first.");
            _port.VerifyAvailable();
            var observation = _port.Observe();
            if (_port.ConflictReason is { } conflict) throw new InvalidOperationException(conflict);
            if (destination.WorldId == 0 || string.IsNullOrWhiteSpace(destination.WorldName)) throw new InvalidOperationException("Destination world is invalid.");
            if (observation.ContentId == 0 || observation.HomeWorldId == 0 || !observation.Ready)
            {
                transient = observation.NotReadyTransient;
                throw new InvalidOperationException(observation.NotReadyReason is { Length: > 0 } blocker
                    ? $"{blocker}; wait until safe to travel."
                    : "Log in and close blocking interactions; wait until safe to travel.");
            }
            if (observation.Busy)
            {
                transient = true;
                throw new InvalidOperationException("Lifestream is busy; wait for its current operation.");
            }
            if (observation.MarketboardOpen && observation.WorldId != destination.WorldId)
                throw new InvalidOperationException("Close the current marketboard before changing worlds.");
            if (!_port.CanVisit(destination))
                throw new InvalidOperationException("Lifestream cannot visit this destination from the current world/DC.");
            return true;
        }
        catch (Exception ex) { reason = ex.GetBaseException().Message; return false; }
    }

    public bool Start(MarketTravelDestination destination, TimeSpan now, out string reason)
        => Start(destination, now, returningHome: false, out reason);

    public bool StartReturnHome(MarketTravelDestination destination, TimeSpan now, out string reason)
        => Start(destination, now, returningHome: true, out reason);

    private bool Start(MarketTravelDestination destination, TimeSpan now, bool returningHome, out string reason)
    {
        if (!CanStart(destination, out reason)) return false;
        MarketTravelObservation observation;
        try
        {
            observation = _port.Observe();
            if (observation.ContentId == 0 || observation.HomeWorldId == 0 || !observation.Ready || observation.Busy)
                throw new InvalidOperationException("Player/travel readiness changed; confirm again when ready.");
            if (returningHome && destination.WorldId != observation.HomeWorldId)
                throw new InvalidOperationException("Return destination is not the character's home world.");
        }
        catch (Exception ex) { reason = ex.GetBaseException().Message; return false; }
        RequestId = Guid.NewGuid();
        FailedStage = null;
        Destination = destination;
        LastObservation = observation;
        _character = observation.ContentId;
        _homeWorld = observation.HomeWorldId;
        _originWorld = observation.WorldId;
        _returningHome = returningHome;
        _worldChangeRetryAt = null;
        _submitted = _sawBusy = false;
        _congestionReported = false;
        _congestionAbortSent = false;
        _worldVisitBecameIdle = false;
        _stopReason = null;
        SettledCongestedWorldId = 0;
        SearchStarted = false;
        _readySince = null;
        BlocksAutomation = true;
        SetState(MarketTravelState.Validating, "Destination validated; reserving movement");
        try
        {
            // Recheck immediately before submission. IPC calls may have side effects
            // even when they throw, so set submitted before entering them.
            if (_port.ConflictReason is { } conflict) throw new InvalidOperationException(conflict);
            if (observation.WorldId == destination.WorldId)
            {
                _deadline = now + TimeSpan.FromMinutes(5);
                SetState(MarketTravelState.WaitingForReadiness, "Waiting for destination readiness");
            }
            else
            {
                _deadline = now + TimeSpan.FromMinutes(15);
                _ackDeadline = now + TimeSpan.FromSeconds(15);
                SetState(MarketTravelState.ChangingWorld, "Changing world");
                _submitted = true;
                if (!_port.ChangeWorld(destination.WorldId))
                {
                    _submitted = false; // Verified IPC false means no request accepted, so one retry is safe.
                    _worldChangeRetryAt = now + WorldChangeRetryDelay;
                    SetState(MarketTravelState.ChangingWorld,
                        $"Lifestream rejected the world change; retrying in {WorldChangeRetryDelay.TotalSeconds:0} s");
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Fail(ex.GetBaseException().Message);
            reason = Status;
            return false;
        }
    }

    internal void ObserveWorldVisitLogMessage(uint logMessageId)
    {
        if (logMessageId == WorldVisitCongestionLogMessageId && State == MarketTravelState.ChangingWorld && _submitted)
            _congestionReported = true;
    }

    public void Tick(TimeSpan now)
    {
        if (!BlocksAutomation) return;
        try
        {
            _port.VerifyAvailable();
            var observed = LastObservation = _port.Observe();
            var sameCharacter = observed.ContentId == _character && observed.HomeWorldId == _homeWorld;
            var stable = sameCharacter && observed.Ready && !observed.Busy && _port.ConflictReason == null;
            if (stable) _readySince ??= now;
            else _readySince = null;
            if (State == MarketTravelState.Failed) return;
            if (observed.ContentId != 0 && !sameCharacter) throw new InvalidOperationException("A different character is logged in; no follow-up will be submitted.");
            if (_port.ConflictReason is { } conflict) throw new InvalidOperationException(conflict);
            if (State == MarketTravelState.SettlingCongestion)
            {
                var destination = Destination!;
                if (IsStable(now))
                {
                    SettledCongestedWorldId = destination.WorldId;
                    _submitted = false;
                    Fail($"{destination.WorldName} is congested. World visit settled without opening a Market Board.");
                }
                else if (now >= _deadline)
                    throw new TimeoutException($"{destination.WorldName} is congested and Lifestream did not settle. Stop Lifestream manually if needed, then recover.");
                // Let Lifestream close its world-selection dialog before aborting its retry.
                else if (!_congestionAbortSent && !_worldVisitBecameIdle && sameCharacter && observed.WorldId == _originWorld
                    && observed.Busy && observed.Ready && !observed.MarketboardOpen)
                {
                    _congestionAbortSent = true;
                    try { _port.AbortWorldVisit(); }
                    catch (Exception ex)
                    {
                        Fail($"Could not abort the congested visit to {destination.WorldName}: {ex.GetBaseException().Message}. Stop Lifestream manually if needed, then recover.");
                    }
                }
                if (!observed.Busy) _worldVisitBecameIdle = true;
                return;
            }
            if (State == MarketTravelState.StoppingFollowup)
            {
                if (IsStable(now)) Finish(_stopReason ?? "Follow-up stopped; submitted Lifestream travel was not aborted.");
                else if (now >= _deadline) throw new TimeoutException("Waiting for submitted travel to settle. Stop Lifestream manually if needed, then recover.");
                return;
            }
            if (now >= _deadline) throw new TimeoutException("Travel timed out. No further commands will be submitted; inspect Lifestream and recover.");
            if (State == MarketTravelState.ChangingWorld && _worldChangeRetryAt is { } retryAt)
            {
                if (now < retryAt) return;
                var destination = Destination!;
                _worldChangeRetryAt = null;
                // Nothing was accepted the first time; resubmit only from the same safe starting point.
                if (!sameCharacter || observed.WorldId != _originWorld)
                    throw new InvalidOperationException("Character or world changed before the world-change retry; nothing was resubmitted.");
                if (!observed.Ready || observed.Busy)
                    throw new InvalidOperationException($"World-change retry skipped: {observed.NotReadyReason ?? (observed.Busy ? "Lifestream is busy" : "travel is not safe")}.");
                if (!_port.CanVisit(destination))
                    throw new InvalidOperationException("Lifestream can no longer visit this destination; nothing was resubmitted.");
                _sawBusy = false;
                _congestionReported = false;
                _ackDeadline = now + TimeSpan.FromSeconds(15);
                SetState(MarketTravelState.ChangingWorld, "Changing world (retry)");
                _submitted = true;
                if (!_port.ChangeWorld(destination.WorldId))
                {
                    _submitted = false;
                    throw new InvalidOperationException("Lifestream rejected the world-change request twice.");
                }
                return;
            }
            if (State == MarketTravelState.ChangingWorld)
            {
                var destination = Destination!;
                _worldVisitBecameIdle |= _sawBusy && !observed.Busy && sameCharacter && observed.WorldId == _originWorld;
                if (_congestionReported)
                {
                    _congestionReported = false;
                    if (sameCharacter && _originWorld != 0 && observed.WorldId == _originWorld
                        && observed.WorldId != destination.WorldId && !observed.MarketboardOpen)
                    {
                        _readySince = null;
                        _deadline = now + TimeSpan.FromSeconds(30);
                        _worldVisitBecameIdle |= !observed.Busy;
                        SetState(MarketTravelState.SettlingCongestion, $"{destination.WorldName} is congested; waiting for Lifestream to settle.");
                        return;
                    }
                    if (!sameCharacter || observed.WorldId != destination.WorldId)
                        throw new InvalidOperationException($"Reported congestion for {destination.WorldName}, but the active world visit could not be verified. Inspect Lifestream travel and recover.");
                }
                _sawBusy |= observed.Busy;
                if (sameCharacter && observed.WorldId == destination.WorldId)
                {
                    _readySince = null;
                    SetState(MarketTravelState.WaitingForReadiness, "Waiting for destination readiness");
                    return;
                }
                if (!_sawBusy && now >= _ackDeadline)
                    throw new TimeoutException("Lifestream did not begin world travel or reach the destination.");
                return; // Logout/title-screen/loading are expected during cross-DC travel.
            }
            if (!sameCharacter || !observed.Ready) return;
            if (observed.WorldId != Destination!.WorldId)
                throw new InvalidOperationException("Current world no longer matches the requested destination.");
            if (State == MarketTravelState.WaitingForReadiness)
            {
                if (!IsStable(now)) return;
                if (_returningHome)
                {
                    Finish("Arrived and ready on the home world.");
                    return;
                }
                if (observed.MarketboardOpen) { SearchAndFinish("Marketboard already open on destination world."); return; }
                _submitted = true;
                _sawBusy = false;
                _readySince = null;
                _deadline = now + TimeSpan.FromMinutes(5);
                _ackDeadline = now + TimeSpan.FromSeconds(15);
                SetState(MarketTravelState.GoingToMarketboard, "Travelling to Ul’dah marketboard");
                _port.GoToMarketboard();
                return;
            }
            if (State == MarketTravelState.GoingToMarketboard)
            {
                _sawBusy |= observed.Busy;
                if (observed.MarketboardOpen && IsStable(now)) SearchAndFinish("Arrived; marketboard open on requested world.");
                else if (!_sawBusy && !observed.MarketboardOpen && now >= _ackDeadline)
                    throw new TimeoutException("Lifestream marketboard shortcut did not start or open the marketboard.");
            }
        }
        catch (Exception ex) { _readySince = null; Fail(ex.GetBaseException().Message); }
    }

    public void StopFollowup(TimeSpan now, string? reason = null)
    {
        if (!BlocksAutomation || State is MarketTravelState.StoppingFollowup or MarketTravelState.SettlingCongestion) return;
        _stopReason = reason;
        _readySince = null;
        _deadline = now + TimeSpan.FromMinutes(5);
        SetState(MarketTravelState.StoppingFollowup, "Follow-up stopped; waiting for submitted travel to settle");
    }

    public bool Recover(TimeSpan now)
    {
        if (!BlocksAutomation || State != MarketTravelState.Failed) return false;
        Tick(now);
        if (!IsStable(now)) return false;
        Finish("Travel recovered manually; no return or follow-up submitted.");
        return true;
    }

    private bool IsStable(TimeSpan now) => _readySince is { } since && now - since >= TimeSpan.FromMilliseconds(500);
    private void SearchAndFinish(string arrivalMessage)
    {
        try
        {
            SearchStarted = _port.TrySearchItem(Destination!, out var reason);
            Finish(SearchStarted
                ? $"{arrivalMessage} Searching for {Destination!.ItemName}."
                : $"{arrivalMessage} Could not start item search: {reason}");
        }
        catch (Exception ex)
        {
            SearchStarted = false;
            Finish($"{arrivalMessage} Could not start item search; search manually. {ex.GetBaseException().Message}");
        }
    }

    private void Finish(string message)
    {
        BlocksAutomation = false;
        SetState(MarketTravelState.Complete, message);
        _port.Notify(Status, false);
    }
    private void Fail(string message)
    {
        BlocksAutomation = _submitted;
        if (State == MarketTravelState.Failed && Status == message) return;
        if (State != MarketTravelState.Failed) FailedStage = State;
        SetState(MarketTravelState.Failed, message);
        _port.Notify(Status, true);
    }
    private void SetState(MarketTravelState state, string message)
    {
        State = state;
        Status = message;
        _port.Log($"[Marketboard Travel][{RequestId}][{Destination?.WorldName}] {state}: {message}");
    }
}
