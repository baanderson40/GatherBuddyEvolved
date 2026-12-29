using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class MarketboardTravelTests
{
    private static readonly MarketTravelDestination Target = new(40, "Jenova", "Aether", 5057, "Electrum Ingot", false);
    private const uint CongestionLogMessageId = 9427;
    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
    private sealed class Port : IMarketTravelPort
    {
        public MarketTravelObservation Observation = new(42, 63, 63, true, false, false);
        private string? _conflictReason;
        public bool AutoRetainerAggregateBusy, AutoRetainerMultiMode, MirrorLifestreamBusy;
        public bool? AutoRetainerSuppressed;
        public Func<bool>? OwnsTravel;
        public string? ConflictReason
        {
            get => _conflictReason ?? (MarketTravelConflictPolicy.AutoRetainerBlocks(OwnsTravel?.Invoke() == true,
                 AutoRetainerMultiMode, AutoRetainerAggregateBusy || MirrorLifestreamBusy && Observation.Busy, AutoRetainerSuppressed)
                ? "AutoRetainer processing" : null);
            set => _conflictReason = value;
        }
        public bool Available = true, Eligible = true, Accepted = true, ThrowChange, ThrowMarket, SearchAccepted = true;
        public int Changes, Markets, Searches, Aborts;
        public bool ThrowAbort;
        public uint RequestedWorld;
        public MarketTravelDestination? SearchedDestination;
        public string SearchFailure = "Search unavailable";
        public List<string> Logs = new();
        public List<(string Message, bool Error)> Notices = new();
        public void VerifyAvailable() { if (!Available) throw new InvalidOperationException("IPC missing"); }
        public MarketTravelObservation Observe() => Observation;
        public bool CanVisit(MarketTravelDestination destination) => Eligible;
        public bool ChangeWorld(uint worldId)
        {
            Changes++; RequestedWorld = worldId;
            if (ThrowChange) throw new InvalidOperationException("IPC threw after possible submission");
            return Accepted;
        }
        public void GoToMarketboard()
        {
            Markets++;
            if (ThrowMarket) throw new InvalidOperationException("Shortcut IPC failed");
        }
        public void AbortWorldVisit()
        {
            Aborts++;
            if (ThrowAbort) throw new InvalidOperationException("Abort failed");
        }
        public bool TrySearchItem(MarketTravelDestination destination, out string reason)
        {
            Searches++;
            SearchedDestination = destination;
            reason = SearchAccepted ? string.Empty : SearchFailure;
            return SearchAccepted;
        }
        public void Log(string message) => Logs.Add(message);
        public void Notify(string message, bool error) => Notices.Add((message, error));
    }

    [Fact]
    public void CongestionAbortsOnceAfterDialogClosesAndBlocksTheNextWorldUntilStableIdle()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { Busy = true, Ready = false };
        coordinator.ObserveWorldVisitLogMessage(CongestionLogMessageId);
        coordinator.Tick(At(1));
        coordinator.Tick(At(2));
        Assert.Equal(0, port.Aborts);
        Assert.Equal(MarketTravelState.SettlingCongestion, coordinator.State);

        port.Observation = port.Observation with { Ready = true };
        coordinator.Tick(At(3));
        coordinator.ObserveWorldVisitLogMessage(CongestionLogMessageId);
        coordinator.Tick(At(4));
        Assert.Equal(1, port.Aborts);
        var fallback = Target with { WorldId = 73, WorldName = "Adamantoise" };
        Assert.False(coordinator.Start(fallback, At(4), out _));
        Assert.Equal(1, port.Changes);

        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(5));
        Assert.True(coordinator.BlocksAutomation);
        coordinator.Tick(At(5.5));
        Assert.Equal(Target.WorldId, coordinator.SettledCongestedWorldId);
        Assert.Equal(0, port.Markets);
        Assert.Equal(0, port.Searches);
        Assert.True(coordinator.Start(fallback, At(6), out _));
        Assert.Equal(2, port.Changes);
        Assert.Equal(fallback.WorldId, port.RequestedWorld);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrUnsettledCongestionAbortKeepsTheMovementLock(bool throwAbort)
    {
        var port = new Port { ThrowAbort = throwAbort };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { Busy = true };
        coordinator.ObserveWorldVisitLogMessage(CongestionLogMessageId);
        coordinator.Tick(At(1));
        coordinator.Tick(At(2));
        coordinator.Tick(At(32));
        Assert.Equal(1, port.Aborts);
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.Equal(0u, coordinator.SettledCongestedWorldId);
        Assert.True(coordinator.BlocksAutomation);
    }

    [Fact]
    public void OrdinaryTimeoutDoesNotAbortOrAllowAnOverlappingVisit()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { Busy = true };
        coordinator.ObserveWorldVisitLogMessage(9426); // A different congestion notice.
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.ChangingWorld, coordinator.State);
        coordinator.StopFollowup(At(1.5), "Guided travel timed out.");
        coordinator.Tick(At(2));
        Assert.False(coordinator.Start(Target, At(2), out _));
        Assert.Equal(0, port.Aborts);
        Assert.Equal(1, port.Changes);

        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(3));
        coordinator.Tick(At(3.5));
        Assert.False(coordinator.BlocksAutomation);
        Assert.False(coordinator.SearchStarted);
    }

    [Fact]
    public void CongestionDoesNotAbortAfterAnotherCharacterLogsIn()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { Busy = true };
        coordinator.ObserveWorldVisitLogMessage(CongestionLogMessageId);
        coordinator.Tick(At(1));
        port.Observation = port.Observation with { ContentId = 18 };
        coordinator.Tick(At(2));

        Assert.Equal(0, port.Aborts);
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    public void AutoRetainerAggregateBusyIsOnlyAStartConflict(bool ownsTravel, bool multiMode, bool busy, bool blocks)
        => Assert.Equal(blocks, MarketTravelConflictPolicy.AutoRetainerBlocks(ownsTravel, multiMode, busy));

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, null, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public void EnabledMultiModeRequiresVerifiedSuppressionAndIdleAtAdmission(
        bool ownsTravel, bool busy, bool? suppressed, bool blocks)
        => Assert.Equal(blocks, MarketTravelConflictPolicy.AutoRetainerBlocks(ownsTravel, multiMode: true, busy, suppressed));

    [Fact]
    public void ReturningHomeWaitsForOriginalCharacterAndStableReadinessWithoutOpeningBoard()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.StartReturnHome(new(63, "Gilgamesh", "Aether", 0, "", false), At(0), out _));
        Assert.Equal(63u, port.RequestedWorld);

        port.Observation = new(0, 0, 0, false, true, false);
        coordinator.Tick(At(6));
        Assert.Equal(MarketTravelState.ChangingWorld, coordinator.State);

        port.Observation = new(42, 63, 63, true, true, false);
        coordinator.Tick(At(12));
        Assert.Equal(MarketTravelState.WaitingForReadiness, coordinator.State);
        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(13));
        Assert.True(coordinator.BlocksAutomation);
        coordinator.Tick(At(13.5));

        Assert.Equal(MarketTravelState.Complete, coordinator.State);
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
        Assert.Equal(0, port.Searches);
    }

    [Fact]
    public void ReturningHomeRejectsAnotherWorldBeforeSubmission()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.False(coordinator.StartReturnHome(Target, At(0), out _));
        Assert.Equal(0, port.Changes);
    }

    [Fact]
    public void OwnedLifestreamTravelDoesNotFailWhenAutoRetainerMirrorsItsBusyState()
    {
        var port = new Port { MirrorLifestreamBusy = true };
        var coordinator = new MarketboardTravelCoordinator(port);
        port.OwnsTravel = () => coordinator.BlocksAutomation;
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.ChangingWorld, coordinator.State);
        // AR may briefly retain its own ancillary task after the travel busy flag.
        port.AutoRetainerAggregateBusy = true;
        port.Observation = port.Observation with { Busy = false, WorldId = 40 };
        coordinator.Tick(At(2));
        coordinator.Tick(At(3));
        coordinator.Tick(At(3.5));
        Assert.Equal(1, port.Markets);
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(4));
        port.Observation = port.Observation with { Busy = false, MarketboardOpen = true };
        coordinator.Tick(At(5));
        coordinator.Tick(At(5.5));
        Assert.Equal(MarketTravelState.Complete, coordinator.State);
        Assert.False(coordinator.BlocksAutomation);
        Assert.DoesNotContain(port.Notices, notice => notice.Error);
        // Aggregate busy must still prevent another travel request before ownership.
        Assert.False(coordinator.CanStart(Target, out _));
    }

    [Fact]
    public void RealAutoRetainerMultiModeStillInterruptsOwnedTravel()
    {
        var port = new Port { MirrorLifestreamBusy = true };
        var coordinator = new MarketboardTravelCoordinator(port);
        port.OwnsTravel = () => coordinator.BlocksAutomation;
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.AutoRetainerMultiMode = true;
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
    }

    [Fact]
    public void LosingSuppressionDuringOwnedTravelStopsFollowup()
    {
        var port = new Port { AutoRetainerMultiMode = true, AutoRetainerSuppressed = true, MirrorLifestreamBusy = true };
        var coordinator = new MarketboardTravelCoordinator(port);
        port.OwnsTravel = () => coordinator.BlocksAutomation;
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.ChangingWorld, coordinator.State);

        port.AutoRetainerSuppressed = false;
        coordinator.Tick(At(2));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("not ready")]
    [InlineData("logged out")]
    [InlineData("unsupported")]
    [InlineData("missing IPC")]
    [InlineData("automation")]
    [InlineData("market open")]
    public void UnsafeStartsAreRejectedWithoutSubmittingOrAcquiringGate(string blocker)
    {
        var port = new Port();
        switch (blocker)
        {
            case "busy": port.Observation = port.Observation with { Busy = true }; break;
            case "not ready": port.Observation = port.Observation with { Ready = false }; break;
            case "logged out": port.Observation = port.Observation with { ContentId = 0 }; break;
            case "unsupported": port.Eligible = false; break;
            case "missing IPC": port.Available = false; break;
            case "automation": port.ConflictReason = "queue active"; break;
            case "market open": port.Observation = port.Observation with { MarketboardOpen = true }; break;
        }
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.False(coordinator.Start(Target, At(0), out var reason));
        Assert.NotEmpty(reason);
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Changes + port.Markets);
    }

    [Fact]
    public void TravelSelectionRechecksReadinessAfterMenuWasOpened()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.CanStart(Target, out _));
        port.ConflictReason = "vendor started";
        Assert.False(coordinator.Start(Target, At(0), out var reason));
        Assert.Equal("vendor started", reason);
        Assert.Equal(0, port.Changes);
    }

    [Fact]
    public void SameWorldSkipsTransferAndSubmitsShortcutOnceAfterStableReadiness()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.499));
        Assert.Equal(0, port.Markets);
        coordinator.Tick(At(0.5));
        coordinator.Tick(At(0.6));
        Assert.Equal(0, port.Changes);
        Assert.Equal(1, port.Markets);
        Assert.True(coordinator.BlocksAutomation);
    }

    [Fact]
    public void AlreadyOpenMarketboardCompletesWithoutAnyTravelCommand()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, true) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));
        Assert.Equal(MarketTravelState.Complete, coordinator.State);
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Changes + port.Markets);
        Assert.Equal(1, port.Searches);
        Assert.Equal(Target, port.SearchedDestination);
        Assert.True(coordinator.SearchStarted);
    }

    [Fact]
    public void ConsecutiveRequestsOnAnOpenBoardSearchWithoutTravellingAgain()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, true) };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));

        var nextItem = Target with { ItemId = 12223, ItemName = "Raw Celestine" };
        Assert.True(coordinator.Start(nextItem, At(1), out _));
        coordinator.Tick(At(1));
        coordinator.Tick(At(1.5));

        Assert.Equal(MarketTravelState.Complete, coordinator.State);
        Assert.Equal(0, port.Changes + port.Markets);
        Assert.Equal(2, port.Searches);
        Assert.Equal(nextItem, port.SearchedDestination);
    }

    [Fact]
    public void CrossDcLogoutAndLoadingKeepOwnershipUntilCharacterWorldAndMarketAreVerified()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        Assert.Equal(40u, port.RequestedWorld);
        port.Observation = new(0, 0, 0, false, true, false);
        coordinator.Tick(At(1));
        coordinator.Tick(At(60));
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
        port.Observation = new(42, 63, 40, false, true, false);
        coordinator.Tick(At(61));
        port.Observation = port.Observation with { Ready = true, Busy = false };
        coordinator.Tick(At(62));
        coordinator.Tick(At(62.5));
        Assert.Equal(1, port.Markets);
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(63));
        port.Observation = port.Observation with { Busy = false, MarketboardOpen = true };
        coordinator.Tick(At(64));
        Assert.True(coordinator.BlocksAutomation);
        coordinator.Tick(At(64.5));
        Assert.Equal(MarketTravelState.Complete, coordinator.State);
        Assert.Equal(1, port.Changes);
        Assert.Equal(1, port.Markets);
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(1, port.Searches);
        Assert.Equal(Target, port.SearchedDestination);
        Assert.Single(port.Notices);
        Assert.False(port.Notices[0].Error);
    }

    [Fact]
    public void SearchFailureDoesNotKeepTravelAutomationBlocked()
    {
        var port = new Port
        {
            Observation = new(42, 63, 40, true, false, true),
            SearchAccepted = false,
        };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));

        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));

        Assert.Equal(MarketTravelState.Complete, coordinator.State);
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(1, port.Searches);
        Assert.Contains("Could not start item search", coordinator.Status, StringComparison.Ordinal);
        Assert.False(coordinator.SearchStarted);
    }

    [Fact]
    public void IdleAloneDoesNotProveWorldArrival()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.ChangingWorld, coordinator.State);
        coordinator.Tick(At(15));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
    }

    [Fact]
    public void RejectedWorldChangeRetriesOnceThenReleasesGateWithoutMarketboardFollowup()
    {
        var port = new Port { Accepted = false };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        Assert.Equal(1, port.Changes);
        coordinator.Tick(At(9));
        Assert.Equal(1, port.Changes);                       // waits the full 10 s
        coordinator.Tick(At(10));
        Assert.Equal(2, port.Changes);
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.Contains("twice", coordinator.Status);
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
        coordinator.Tick(At(30));
        Assert.Equal(2, port.Changes);                       // no third submission
    }

    [Fact]
    public void RejectedWorldChangeRetrySucceeds()
    {
        var port = new Port { Accepted = false };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Accepted = true;
        coordinator.Tick(At(10));
        Assert.Equal(2, port.Changes);
        Assert.Equal(MarketTravelState.ChangingWorld, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        port.Observation = port.Observation with { WorldId = Target.WorldId };
        coordinator.Tick(At(11));
        Assert.Equal(MarketTravelState.WaitingForReadiness, coordinator.State);
    }

    [Fact]
    public void WorldChangeRetryIsSkippedWhenTravelIsNoLongerSafe()
    {
        var port = new Port { Accepted = false };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Accepted = true;
        port.Observation = port.Observation with { Ready = false, NotReadyReason = "In combat", NotReadyTransient = true };
        coordinator.Tick(At(10));
        Assert.Equal(1, port.Changes);
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.Contains("In combat", coordinator.Status);
        Assert.False(coordinator.BlocksAutomation);
    }

    [Fact]
    public void WorldChangeRetryIsSkippedAfterCharacterChange()
    {
        var port = new Port { Accepted = false };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.True(coordinator.Start(Target, At(0), out _));
        port.Observation = port.Observation with { ContentId = 0, HomeWorldId = 0, WorldId = 0, Ready = false };
        coordinator.Tick(At(10));
        Assert.Equal(1, port.Changes);
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
    }

    [Fact]
    public void WorldChangeThatThrowsIsNotRetried()
    {
        var port = new Port { ThrowChange = true };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.False(coordinator.Start(Target, At(0), out _));
        coordinator.Tick(At(10));
        coordinator.Tick(At(30));
        Assert.Equal(1, port.Changes);
        Assert.True(coordinator.BlocksAutomation);           // outcome uncertain: manual recovery
    }

    [Fact]
    public void ThrowingWorldIpcRetainsGateBecauseSubmissionMayHaveOccurred()
    {
        var port = new Port { ThrowChange = true };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.False(coordinator.Start(Target, At(0), out _));
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
    }

    [Fact]
    public void WrongCharacterNeverGetsFollowupAndCannotReleaseRecoveryGate()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        port.Observation = new(99, 63, 40, true, false, true);
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.False(coordinator.Recover(At(2)));
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
    }

    [Fact]
    public void DifferentHomeWorldAlsoInvalidatesCharacterIdentity()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        port.Observation = new(42, 99, 40, true, false, false);
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.Equal(0, port.Markets);
    }

    [Fact]
    public void ReadinessMustStayStableAndBusyResetsDebounce()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(0));
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(0.4));
        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(1));
        coordinator.Tick(At(1.49));
        Assert.Equal(0, port.Markets);
        coordinator.Tick(At(1.5));
        Assert.Equal(1, port.Markets);
    }

    [Fact]
    public void WrongWorldAfterArrivalFailsWithoutSubmittingShortcut()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        port.Observation = port.Observation with { WorldId = 40 };
        coordinator.Tick(At(1));
        port.Observation = port.Observation with { WorldId = 99 };
        coordinator.Tick(At(2));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
    }

    [Fact]
    public void NoOpShortcutTimesOutWithoutRepeatedSubmission()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));
        coordinator.Tick(At(16));
        coordinator.Tick(At(17));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(1, port.Markets);
        Assert.Single(port.Notices);
    }

    [Fact]
    public void IdleAfterShortcutDoesNotCountAsArrivalWithoutOpenMarketboard()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(1));
        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(2));
        coordinator.Tick(At(3));
        Assert.Equal(MarketTravelState.GoingToMarketboard, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        coordinator.Tick(At(301));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.Equal(1, port.Markets);
    }

    [Fact]
    public void StopAfterShortcutWaitsForSubmittedRouteWithoutResubmitting()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));
        port.Observation = port.Observation with { Busy = true };
        coordinator.StopFollowup(At(1));
        coordinator.Tick(At(2));
        Assert.True(coordinator.BlocksAutomation);
        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(3));
        coordinator.Tick(At(3.5));
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(1, port.Markets);
        Assert.Equal(0, port.Changes);
    }

    [Fact]
    public void RepeatedStopDoesNotExtendCleanupDeadline()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.StopFollowup(At(1));
        port.Observation = port.Observation with { Busy = true };
        coordinator.StopFollowup(At(200));
        coordinator.Tick(At(302));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
    }

    [Fact]
    public void ThrowingShortcutNeverGetsAutomaticallyRetried()
    {
        var port = new Port { ThrowMarket = true, Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(1, port.Markets);
    }

    [Fact]
    public void StopFollowupDrainsWorldTravelWithoutMarketboardSubmissionOrAbort()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.StopFollowup(At(1));
        port.Observation = new(0, 0, 0, false, true, false);
        coordinator.Tick(At(2));
        Assert.True(coordinator.BlocksAutomation);
        port.Observation = new(42, 63, 40, true, false, false);
        coordinator.Tick(At(3));
        coordinator.Tick(At(3.5));
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
        Assert.Equal(1, port.Changes);
    }

    [Fact]
    public void StopBeforeAnySubmissionDoesNotStartAnything()
    {
        var port = new Port { Observation = new(42, 63, 40, true, false, false) };
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        coordinator.StopFollowup(At(0));
        coordinator.Tick(At(0));
        coordinator.Tick(At(0.5));
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Changes + port.Markets);
    }

    [Fact]
    public void TransferTimeoutRetainsGateAndRecoveryRequiresIdleOriginalCharacterFor500Ms()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        port.Observation = port.Observation with { Busy = true };
        coordinator.Tick(At(1));
        coordinator.Tick(At(901));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.False(coordinator.Recover(At(902)));
        port.Observation = port.Observation with { Busy = false };
        coordinator.Tick(At(903));
        Assert.False(coordinator.Recover(At(903.49)));
        Assert.True(coordinator.Recover(At(903.5)));
        Assert.False(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
    }

    [Fact]
    public void ConflictingAutomationDetectedMidTravelFailsAndBlocksFurtherStages()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        port.ConflictReason = "external AutoRetainer started";
        coordinator.Tick(At(1));
        Assert.Equal(MarketTravelState.Failed, coordinator.State);
        Assert.True(coordinator.BlocksAutomation);
        Assert.Equal(0, port.Markets);
        Assert.False(coordinator.Recover(At(2)));
    }

    [Fact]
    public void MissingIpcMidTravelRetainsGateAndDoesNotFloodLogs()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        port.Available = false;
        coordinator.Tick(At(1));
        coordinator.Tick(At(2));
        coordinator.Tick(At(3));
        Assert.True(coordinator.BlocksAutomation);
        Assert.Single(port.Notices);
        Assert.Equal(3, port.Logs.Count);
    }

    [Fact]
    public void ConcurrentTravelStartCannotReplaceCapturedDestination()
    {
        var port = new Port();
        var coordinator = new MarketboardTravelCoordinator(port);
        coordinator.Start(Target, At(0), out _);
        Assert.False(coordinator.Start(Target with { WorldId = 99, WorldName = "Other" }, At(1), out _));
        Assert.Equal(Target, coordinator.Destination);
        Assert.Equal(1, port.Changes);
        Assert.NotEqual(Guid.Empty, coordinator.RequestId);
    }

    [Fact]
    public void ReadinessFailureNamesTheBlockerAndMarksItTransient()
    {
        var port = new Port { Observation = new(42, 63, 63, false, false, false, "In combat", true) };
        var coordinator = new MarketboardTravelCoordinator(port);
        Assert.False(coordinator.CanStart(Target, out var reason, out var transient));
        Assert.Equal("In combat; wait until safe to travel.", reason);
        Assert.True(transient);
        Assert.False(coordinator.Start(Target, At(0), out _));
        Assert.Equal(0, port.Changes);
    }

    [Fact]
    public void DialogBlockerIsNotTransient()
    {
        var port = new Port { Observation = new(42, 63, 63, false, false, false, "Crafting Log is open; close it", false) };
        Assert.False(new MarketboardTravelCoordinator(port).CanStart(Target, out var reason, out var transient));
        Assert.StartsWith("Crafting Log is open", reason);
        Assert.False(transient);
    }

    [Fact]
    public void MissingIpcAndExistingTravelAreNotTransient()
    {
        var port = new Port { Available = false };
        Assert.False(new MarketboardTravelCoordinator(port).CanStart(Target, out _, out var transient));
        Assert.False(transient);

        var busy = new Port();
        var coordinator = new MarketboardTravelCoordinator(busy);
        Assert.True(coordinator.Start(Target, At(0), out _));
        Assert.False(coordinator.CanStart(Target, out _, out transient));
        Assert.False(transient);
    }

    [Fact]
    public void LifestreamBusyIsTransient()
    {
        var port = new Port { Observation = new(42, 63, 63, true, true, false) };
        Assert.False(new MarketboardTravelCoordinator(port).CanStart(Target, out _, out var transient));
        Assert.True(transient);
    }

    [Theory]
    [InlineData(5)]    // clears before the 10 s check
    [InlineData(15)]   // clears before the 30 s check
    public void BlockerThatClearsStartsExactlyOneTravelAtTheNextScheduledCheck(double clearsAt)
    {
        var port = new Port { Observation = new(42, 63, 63, false, false, false, "Navigation is still moving", true) };
        var coordinator = new MarketboardTravelCoordinator(port);
        var gate = new MarketTravelStartGate();
        var checks = new List<double>();
        double? startedAt = null;
        for (var t = 0.0; t <= 40; t += 0.5)
        {
            if (t >= clearsAt) port.Observation = new(42, 63, 63, true, false, false);
            if (coordinator.BlocksAutomation || gate.Waiting && !gate.Due(At(t))) continue;
            checks.Add(t);
            var blocked = !coordinator.CanStart(Target, out _, out var transient) && transient;
            if (gate.Check(blocked, At(t)) == MarketTravelStartGateDecision.Proceed && coordinator.Start(Target, At(t), out _))
                startedAt ??= t;
        }
        Assert.Equal(clearsAt < 10 ? 10.0 : 30.0, startedAt!.Value);
        Assert.Equal(clearsAt < 10 ? new[] { 0.0, 10.0 } : new[] { 0.0, 10.0, 30.0 }, checks);
        Assert.Equal(1, port.Changes);
    }

    [Fact]
    public void GateChecksAtZeroTenAndThirtySecondsThenFails()
    {
        var gate = new MarketTravelStartGate();
        Assert.True(gate.Due(At(0)));
        Assert.Equal(MarketTravelStartGateDecision.Wait, gate.Check(true, At(0)));     // combat
        Assert.False(gate.Due(At(9.9)));
        Assert.True(gate.Due(At(10)));
        Assert.Equal(MarketTravelStartGateDecision.Wait, gate.Check(true, At(10)));    // now navigation: no refill
        Assert.Equal(2, gate.Attempts);
        Assert.False(gate.Due(At(29.9)));
        Assert.True(gate.Due(At(30)));
        Assert.Equal(MarketTravelStartGateDecision.TimedOut, gate.Check(true, At(30)));
        Assert.False(gate.Waiting);
    }

    [Fact]
    public void GateResetsOnClearOrCancel()
    {
        var gate = new MarketTravelStartGate();
        gate.Check(true, At(0));
        Assert.Equal(MarketTravelStartGateDecision.Proceed, gate.Check(false, At(10)));
        Assert.False(gate.Waiting);
        gate.Check(true, At(12));
        gate.Reset();                                                                   // run cancelled / new proposal
        Assert.True(gate.Due(At(13)));
        Assert.Equal(MarketTravelStartGateDecision.Wait, gate.Check(true, At(13)));
        Assert.Equal(1, gate.Attempts);
    }

    [Theory]
    [InlineData(0, false, true, true, true)]
    [InlineData(1, false, true, true, false)]    // one retry only
    [InlineData(0, true, true, true, false)]     // seller results opened: needs the player
    [InlineData(0, false, false, true, false)]   // world changed
    [InlineData(0, false, true, false, false)]   // board closed
    public void SearchRetryPolicy(int retries, bool sellerResultsSeen, bool onWorld, bool boardOpen, bool expected)
        => Assert.Equal(expected, MarketboardSearchRetryPolicy.CanRetry(retries, sellerResultsSeen, onWorld, boardOpen));
}
